using System.Globalization;
using System.Text.Json;
using AlgoTrading.Api.Security;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The things about Dhan that are its own rather than every vendor's: whether the
/// account's token and data plan are alive, its option chain, and its instrument
/// master. Credentials, routing and history go through the shared connector
/// paths like every other vendor's.
/// </summary>
/// <remarks>
/// Authorization is per action, not on the class. ASP.NET requires every
/// attribute to pass, so an AdminOnly policy on the class would silently refuse
/// the Service account on <see cref="Resolve"/> even with the role listed there,
/// and the live feed runs as that account.
/// </remarks>
[Authorize]
[ApiController]
[Route("api/[controller]")]
public class DhanController : ControllerBase
{
    private readonly DhanApiClient _api;
    private readonly DhanOptionChainClient _chain;
    private readonly DhanInstrumentImporter _importer;
    private readonly ISymbolMapper _symbolMapper;
    private readonly DhanLoginFlow _login;
    private readonly DhanChainPollerState _pollerState;

    public DhanController(DhanApiClient api, DhanOptionChainClient chain, DhanInstrumentImporter importer, ISymbolMapper symbolMapper, DhanLoginFlow login, DhanChainPollerState pollerState)
    {
        _api = api;
        _chain = chain;
        _importer = importer;
        _symbolMapper = symbolMapper;
        _login = login;
        _pollerState = pollerState;
    }

    /// <summary>
    /// Where Dhan sends the browser after the daily sign-in: the Redirect URL
    /// registered with the API key. Open to the browser, because Dhan's redirect
    /// carries no platform login; what it can do is bounded by the flow itself —
    /// the tokenId must be consumable with this platform's API secret, and the
    /// account signed in must be the configured client id.
    /// </summary>
    [HttpGet("callback")]
    [AllowAnonymous]
    public async Task<IActionResult> Callback([FromQuery] string? tokenId, CancellationToken cancellationToken)
    {
        try
        {
            await _login.CompleteAsync(tokenId ?? string.Empty, cancellationToken);
            return Redirect($"/system/connectors/{DhanProvider.Key}?connected=1");
        }
        catch (InvalidOperationException ex)
        {
            return Redirect($"/system/connectors/{DhanProvider.Key}?connected=0&reason={Uri.EscapeDataString(ex.Message)}");
        }
    }

    /// <summary>
    /// The client id and token the live feed connects with. A credential, so
    /// only admins and the Service account the feed runs as may read it.
    /// </summary>
    [HttpGet("session")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> Session(CancellationToken cancellationToken)
    {
        try
        {
            var (clientId, token) = await _api.ResolveTokenAsync(cancellationToken);
            return Ok(new { clientId, accessToken = token.Value, source = token.Source, expiresUtc = token.ExpiresUtc });
        }
        catch (DhanApiException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    /// <summary>
    /// Is the token accepted, until when, and is the data plan active? Answered
    /// from Dhan's own profile, so "configured" is never mistaken for "working".
    /// </summary>
    [HttpGet("status")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
    {
        try
        {
            var (_, token) = await _api.ResolveTokenAsync(cancellationToken);
            using var profile = await _api.GetAsync("/profile", DhanRateClass.Data, cancellationToken);
            var root = profile.RootElement;
            string? Read(string name) => root.TryGetProperty(name, out var v) ? v.ToString() : null;

            return Ok(new
            {
                ok = true,
                // "sign-in" (the daily Connect) or "configuration" (a pasted token).
                tokenSource = token.Source,
                signInExpiresUtc = token.ExpiresUtc,
                tokenValidity = Read("tokenValidity"),
                dataPlan = Read("dataPlan"),
                dataValidity = Read("dataValidity"),
                activeSegment = Read("activeSegment"),
            });
        }
        catch (DhanApiException ex)
        {
            // The problem is the answer: shown as state, not as a failed request.
            return Ok(new { ok = false, authFailure = ex.IsAuthFailure, notSubscribed = ex.IsNotSubscribed, error = ex.Message });
        }
    }

    /// <summary>
    /// The automatic PIN + TOTP sign-in: whether it is set up, when it runs, and
    /// what it last did. Names what is missing, never a value.
    /// </summary>
    [HttpGet("auto-sign-in")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> AutoSignInStatus(
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] IBrokerCredentialsProvider credentials,
        [FromServices] DhanAutoSignInState state,
        [FromServices] IBrokerSessionStore sessions,
        CancellationToken cancellationToken)
    {
        var s = settings.CurrentValue;
        var creds = await credentials.GetAsync(DhanProvider.Key, cancellationToken: cancellationToken);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(creds.ClientId)) missing.Add("DHAN_CLIENT_ID");
        if (string.IsNullOrWhiteSpace(s.Pin)) missing.Add("DHAN_PIN");
        if (string.IsNullOrWhiteSpace(s.TotpSecret)) missing.Add("DHAN_TOTP_SECRET");
        var last = await sessions.GetLastForProviderAsync(DhanProvider.Key, cancellationToken);
        var now = DateTime.UtcNow;
        // A Connect pressed during a pause does not pass through the sign-in's state:
        // with a good token there is nothing left to be paused about.
        DateTime? pausedUntil = last is not null && last.IsAuthenticatedAt(now) ? null : state.PausedUntil(now);

        return Ok(new
        {
            configured = missing.Count == 0,
            enabled = s.AutoSignIn.Enabled,
            missing,
            morningFromIst = s.AutoSignIn.MorningFromIst.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            morningUntilIst = s.AutoSignIn.MorningUntilIst.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            stoppedForToday = state.StoppedFor(now),
            codesPausedUntilIst = pausedUntil?.AddMinutes(330).ToString("HH:mm", CultureInfo.InvariantCulture),
            codesToday = state.CodesToday(now),
            maxCodesPerDay = DhanAutoSignInPolicy.MaxCodesPerDay,
            heldByDisconnect = last is { IsActive: false },
            tokenRefused = last is { IsTokenRefused: true },
            lastAttemptUtc = state.LastAttemptUtc,
            lastOk = state.LastOk,
            lastTrigger = state.LastTrigger,
            lastMessage = state.LastMessage,
            lastExpiresUtc = state.LastExpiresUtc,
        });
    }

    /// <summary>
    /// Sign in to Dhan now with the PIN and a TOTP code. <paramref name="trigger"/>
    /// is "console" for the button (always tries) or "morning job" for the 08:45
    /// script, which is held back like the worker with a 409 (switched off,
    /// stopped for today or paused after refused codes, both even across a restart,
    /// or pausing after a failure) and, within two minutes of a sign-in, answered
    /// with that one, not a new code.
    /// A failure is an error status, not 200 with ok:false: a caller that only
    /// checks the status must not read a refused PIN as a sign-in.
    /// </summary>
    /// <remarks>
    /// Takes no cancellation token. The morning job's curl gives up after 30
    /// seconds; hanging up after Dhan had issued the token would have cancelled
    /// the save and lost it, and spent the code. The sign-in is bounded without
    /// it: 30 seconds for each of Dhan's answers, at most three codes when Dhan
    /// refuses the code (one TOTP step of waiting before each), and one sign-in
    /// at a time. The morning job is also held back while the last token is live
    /// or has only just ended (30 Sep).
    /// </remarks>
    [HttpPost("auto-sign-in")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> AutoSignInNow(
        [FromServices] DhanAutoSignInService service,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromQuery] string? trigger)
    {
        string who = trigger == "morning job" ? "morning job" : "console";

        // The worker obeys this switch; the morning job's call used to go
        // straight past it and sign in with the PIN anyway.
        if (who != "console" && !settings.CurrentValue.AutoSignIn.Enabled)
        {
            return Conflict(new
            {
                ok = false,
                message = "Not tried: the automatic Dhan sign-in is switched off (Dhan:AutoSignIn:Enabled is false). Press Connect, or Sign in now on the Dhan page.",
            });
        }

        var result = await service.SignInAsync(who, who == "console" ? $"asked from the console by {User.Identity?.Name ?? "an admin"}" : "asked by the morning job", CancellationToken.None);
        if (result.Ok) return Ok(new { ok = true, message = result.Message, expiresUtc = result.ExpiresUtc });
        if (!result.Tried) return Conflict(new { ok = false, message = $"{result.Message} Press Connect, or Sign in now on the Dhan page." });

        // 400 when it is not set up or Dhan said no; 502 when Dhan was not reached.
        int status = result.Failure == DhanSignInFailure.Unreachable
            ? StatusCodes.Status502BadGateway
            : StatusCodes.Status400BadRequest;
        return StatusCode(status, new { ok = false, message = result.Message });
    }

    /// <summary>Expiries Dhan lists for an index underlying.</summary>
    [HttpGet("expiries")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Expiries([FromQuery] string underlying, CancellationToken cancellationToken)
    {
        try
        {
            var expiries = await _chain.GetExpiriesAsync(underlying, cancellationToken);
            return Ok(new { underlying = underlying.Trim().ToUpperInvariant(), expiries = expiries.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) });
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or DhanApiException)
        {
            return Failure(ex);
        }
    }

    /// <summary>One underlying's option chain with OI, OI change, volume, IV and greeks.</summary>
    /// <param name="underlying">"NIFTY", "BANKNIFTY", "FINNIFTY", "MIDCPNIFTY", "SENSEX", "BANKEX".</param>
    /// <param name="expiry">yyyy-MM-dd.</param>
    [HttpGet("chain")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Chain([FromQuery] string underlying, [FromQuery] string expiry, CancellationToken cancellationToken)
    {
        if (!DateOnly.TryParseExact(expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiryDate))
            return BadRequest(new { message = "expiry must be yyyy-MM-dd." });

        try
        {
            var chain = await _chain.GetChainAsync(underlying, expiryDate, cancellationToken);
            return Ok(new
            {
                underlying = chain.Underlying,
                expiry = chain.Expiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                underlyingPrice = chain.UnderlyingPrice,
                strikes = chain.Rows.Count,
                peakCallOiStrike = chain.PeakCallOiStrike,
                peakPutOiStrike = chain.PeakPutOiStrike,
                putCallOiRatio = chain.PutCallOiRatio,
                rows = chain.Rows.Select(r => new { strike = r.Strike, call = Side(r.Call), put = Side(r.Put) }),
            });
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or DhanApiException)
        {
            return Failure(ex);
        }
    }

    /// <summary>
    /// Downloads Dhan's instrument master and maps every live platform instrument
    /// to its Dhan segment and security id. Takes tens of seconds.
    /// </summary>
    [HttpPost("instruments/import")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> ImportInstruments(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _importer.ImportAsync(cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = ex.Message });
        }
    }

    public sealed record ResolveRequest(IReadOnlyList<string>? Symbols);

    /// <summary>
    /// Dhan's "SEGMENT:SECURITYID:INSTRUMENT" for canonical symbols: what the
    /// live feed subscribes with. Open to the Service account the feed runs as.
    /// </summary>
    [HttpPost("instruments/resolve")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> Resolve([FromBody] ResolveRequest? request, CancellationToken cancellationToken)
    {
        var symbols = (request?.Symbols ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (symbols.Count > 5000) return BadRequest(new { message = "At most 5000 symbols per request." });

        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rest = new List<string>();
        foreach (var symbol in symbols)
        {
            if (DhanInstruments.Indices.TryGetValue(symbol, out var index)) resolved[symbol] = index.ToVendorSymbol();
            else rest.Add(symbol);
        }

        if (rest.Count > 0)
        {
            var mapped = await _symbolMapper.ToVendorManyAsync(rest, DhanProvider.Key, cancellationToken);
            foreach (var symbol in rest)
            {
                if (mapped.TryGetValue(symbol, out var vendor) && DhanInstrument.Parse(vendor) is not null)
                    resolved[symbol] = vendor;
            }
        }

        return Ok(new { resolved, unresolved = symbols.Where(s => !resolved.ContainsKey(s)).ToList() });
    }

    /// <summary>
    /// What the Dhan feed streams beyond the watchlist: indices, nearest futures,
    /// at-the-money options. Read by the feed every few minutes, so it follows
    /// the market through the day.
    /// </summary>
    [HttpGet("universe")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> Universe([FromServices] DhanUniverseBuilder builder, CancellationToken cancellationToken)
    {
        var universe = await builder.GetAsync(cancellationToken);
        return Ok(new
        {
            symbols = universe.Symbols,
            generatedUtc = universe.GeneratedUtc,
            counts = universe.Counts,
            spots = universe.Spots,
            warnings = universe.Warnings,
        });
    }

    /// <summary>Is the chain recorder on, and what did each underlying's last round do?</summary>
    [HttpGet("chain-poller")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public IActionResult ChainPollerStatus([FromServices] Microsoft.Extensions.Options.IOptions<DhanSettings> settings) => Ok(PollerView(settings.Value));

    /// <summary>
    /// Turns the recorder on until the end of the IST day, across API restarts;
    /// Dhan:ChainPoller:Enabled decides from the next day. The morning job calls
    /// this every trading day.
    /// </summary>
    [HttpPost("chain-poller/start")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> StartChainPoller([FromServices] Microsoft.Extensions.Options.IOptions<DhanSettings> settings)
    {
        await _pollerState.SwitchAsync(on: true, User.Identity?.Name);
        return Ok(PollerView(settings.Value));
    }

    /// <summary>Turns the recorder off until the end of the IST day, across API restarts.</summary>
    [HttpPost("chain-poller/stop")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> StopChainPoller([FromServices] Microsoft.Extensions.Options.IOptions<DhanSettings> settings)
    {
        // wasRunning, like the other daemons' stops: market-close.sh reads it,
        // and without it the nightly report always said the recorder "was not
        // running", including on the nights it was switched off.
        bool wasRunning = _pollerState.Enabled;
        await _pollerState.SwitchAsync(on: false, User.Identity?.Name);
        var s = settings.Value;
        return Ok(new
        {
            wasRunning,
            enabled = _pollerState.Enabled,
            configuredEnabled = s.ChainPoller.Enabled,
            intervalSeconds = s.ChainPoller.IntervalSeconds,
            underlyings = s.ChainPoller.UnderlyingList,
            laterExpiryUnderlyings = s.ChainPoller.LaterExpiryUnderlyingList,
            laterExpiryIntervalSeconds = s.ChainPoller.LaterExpiryIntervalSeconds,
            lastRoundStartedUtc = _pollerState.LastRoundStartedUtc,
            lastRoundFinishedUtc = _pollerState.LastRoundFinishedUtc,
            outcomes = _pollerState.Outcomes,
            laterOutcomes = _pollerState.LaterOutcomes,
        });
    }

    /// <summary>
    /// One round now, for the named underlyings or the configured ones. Markets
    /// that are closed are skipped unless <paramref name="evenIfClosed"/>: a closed
    /// market's chain is its last close, and it would be stored stamped now.
    /// </summary>
    [HttpPost("chain-poller/capture")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> CaptureChain(
        [FromServices] DhanChainRecorder recorder,
        [FromServices] Microsoft.Extensions.Options.IOptions<DhanSettings> settings,
        [FromQuery] string? underlyings,
        [FromQuery] bool evenIfClosed,
        CancellationToken cancellationToken)
    {
        var names = string.IsNullOrWhiteSpace(underlyings)
            ? settings.Value.ChainPoller.UnderlyingList
            : underlyings.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outcomes = await recorder.RecordAsync(names, onlyOpenMarkets: !evenIfClosed, cancellationToken);
        return Ok(new { outcomes });
    }

    /// <summary>
    /// The F&amp;O stock option chains and their after-close bar pull: whether they
    /// are on, where today's sweep is, the newest outcome of each stock, why the
    /// last round asked for none, the pause after a refusal, Dhan requests today,
    /// and what is stored for <paramref name="day"/> (today when not given).
    /// </summary>
    [HttpGet("stock-chains")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> StockChainsStatus(
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] DhanStockChainState state,
        [FromServices] DhanStockBarState bars,
        [FromServices] DhanRateGate gate,
        [FromServices] AlgoTrading.Infrastructure.Persistence.TradingDbContext db,
        [FromQuery] DateOnly? day,
        CancellationToken cancellationToken)
    {
        var s = settings.CurrentValue;
        var on = day ?? AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow);
        var from = AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(on);
        var to = AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(on.AddDays(1));
        var stocks = (await DhanFnoStocks.NamesAsync(db, on, cancellationToken)).ToList();

        var chainRows = await db.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.SourceKey == DhanProvider.Key && x.CapturedUtc >= from && x.CapturedUtc < to && stocks.Contains(x.Underlying))
            .GroupBy(x => x.Underlying)
            .Select(g => new { Underlying = g.Key, Rows = g.Count(), Captures = g.Select(x => x.CapturedUtc).Distinct().Count() })
            .ToListAsync(cancellationToken);
        var barRows = await db.OptionContractBars.AsNoTracking()
            .Where(x => x.BarStartUtc >= from && x.BarStartUtc < to)
            .GroupBy(x => x.Underlying)
            .Select(g => new { Underlying = g.Key, Rows = g.Count(), Contracts = g.Select(x => x.Symbol).Distinct().Count() })
            .ToListAsync(cancellationToken);

        var universe = state.Universe;
        return Ok(new
        {
            enabled = s.StockChains.Enabled,
            strikesEachSide = s.StockChains.StrikesEachSide,
            chainCallsPerRound = s.ChainPoller.ChainCallsPerRound,
            chainWindowSeconds = s.ChainPoller.ChainWindowSeconds,
            pullBars = s.StockChains.PullBars,
            sweep = state.Sweep(),
            lastSkip = state.LastSkip,
            universe = universe is null ? null : new { day = universe.Day, stocks = universe.Stocks.Count, warnings = universe.Warnings },
            requestsToday = gate.Today(),
            dataRequestsPerDay = s.DataRequestsPerDay,
            outcomes = state.Outcomes().Take(50),
            stored = new
            {
                day = on,
                chainStocks = chainRows.Count,
                chainRows = chainRows.Sum(r => r.Rows),
                chainCaptures = chainRows.Sum(r => r.Captures),
                barStocks = barRows.Count,
                barContracts = barRows.Sum(r => r.Contracts),
                barRows = barRows.Sum(r => r.Rows),
            },
            barPull = new
            {
                running = bars.Running,
                last = bars.Last,
                retryAfterUtc = bars.RetryAfterUtc,
                daysDone = bars.Done.Order(),
            },
        });
    }

    /// <summary>
    /// One stock-option contract's 1-minute bars with OI on an IST day, from
    /// <c>option_contract_bars</c>: the after-close pull's rows.
    /// </summary>
    /// <param name="symbol">The platform's contract symbol, e.g. NSE:RELIANCE26DEC1350CE.</param>
    [HttpGet("stock-options/bars")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> StockOptionBars(
        [FromQuery] string? symbol,
        [FromQuery] DateOnly? day,
        [FromServices] AlgoTrading.Infrastructure.Persistence.TradingDbContext db,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return BadRequest(new { message = "symbol is required, e.g. NSE:RELIANCE26DEC1350CE." });

        string key = symbol.Trim().ToUpperInvariant();
        var on = day ?? AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow);
        var from = AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(on);
        var to = AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(on.AddDays(1));
        var bars = await db.OptionContractBars.AsNoTracking()
            .Where(b => b.Symbol == key && b.BarStartUtc >= from && b.BarStartUtc < to)
            .OrderBy(b => b.BarStartUtc)
            .Select(b => new { b.BarStartUtc, b.Open, b.High, b.Low, b.Close, b.Volume, b.OpenInterest })
            .ToListAsync(cancellationToken);

        return Ok(new { symbol = key, day = on, resolution = DhanContractBars.Resolution, count = bars.Count, bars });
    }

    /// <summary>
    /// The closing-auction recorder: whether it is on, today's window, what its
    /// last process did, and how many packets of each kind today has stored.
    /// </summary>
    [HttpGet("cas")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> CasStatus(
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] IMarketSessionService sessions,
        [FromServices] DhanCasState state,
        [FromServices] DhanCasStore store,
        CancellationToken cancellationToken)
    {
        var today = AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow);
        var window = AlgoTrading.Api.Services.DhanCasScheduler.WindowFor(sessions, today);
        var day = state.Today(today);
        var cas = settings.CurrentValue.Cas;
        return Ok(new
        {
            enabled = cas.Enabled,
            subscribeIndices = cas.SubscribeIndices,
            firstAuctionDay = AlgoTrading.Infrastructure.Services.EquityMarketHours.ClosingAuctionFrom,
            today,
            window = window is null ? null : new
            {
                connectIst = AlgoTrading.Infrastructure.Services.IstTime.ToIst(window.ConnectUtc).ToString("HH:mm", CultureInfo.InvariantCulture),
                disconnectIst = AlgoTrading.Infrastructure.Services.IstTime.ToIst(window.DisconnectUtc).ToString("HH:mm", CultureInfo.InvariantCulture),
            },
            starts = day.Starts,
            running = day.Running,
            stoppedForToday = day.Stopped,
            lastOutcome = state.LastOutcome,
            lastEndedUtc = state.LastEndedUtc,
            storedToday = await store.CountsAsync(today, cancellationToken),
        });
    }

    /// <summary>
    /// What the closing-auction recorder subscribes: the F&amp;O stocks as NSE_EQ
    /// instruments, and the NSE indices. Read by the recorder as it starts.
    /// </summary>
    [HttpGet("cas/universe")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> CasUniverse([FromServices] DhanCasUniverseBuilder builder, CancellationToken cancellationToken)
    {
        var universe = await builder.BuildAsync(AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow), cancellationToken);
        return Ok(new
        {
            instruments = universe.Instruments.Select(i => new { symbol = i.Symbol, segment = i.Segment, securityId = i.SecurityId, kind = i.Kind }),
            stocks = universe.Stocks,
            indices = universe.Indices,
            warnings = universe.Warnings,
        });
    }

    /// <summary>
    /// The recorder's packets, a couple of seconds' worth at a time, stored as
    /// they came. A batch that does not validate is refused whole.
    /// </summary>
    [HttpPost("cas/packets")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    [RequestSizeLimit(16 * 1024 * 1024)]
    public async Task<IActionResult> CasPackets([FromBody] DhanCasBatch? batch, [FromServices] DhanCasStore store, CancellationToken cancellationToken)
    {
        if (batch is null) return BadRequest(new { message = "No batch." });
        try
        {
            return Ok(new { stored = await store.StoreAsync(batch, cancellationToken) });
        }
        catch (DhanCasBatchException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// The 200-level depth recorder: whether it is on, today's plan (which
    /// contract, when, how many starts), what its last process did, what today
    /// has stored, and the table's size on disk by day.
    /// </summary>
    [HttpGet("depth200")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Depth200Status(
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] IMarketSessionService sessions,
        [FromServices] DhanDepth200Contracts contracts,
        [FromServices] DhanDepth200State state,
        [FromServices] DhanDepth200Store store,
        CancellationToken cancellationToken)
    {
        var depth = settings.CurrentValue.Depth200;
        var today = AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow);
        var plan = await AlgoTrading.Api.Services.DhanDepth200Scheduler.PlanForAsync(sessions, contracts, depth.Underlying, today, cancellationToken);
        var counts = await store.CountsAsync(today, cancellationToken);
        var chunks = await store.ChunkSizesAsync(cancellationToken);

        static string Ist(DateTime utc) => AlgoTrading.Infrastructure.Services.IstTime.ToIst(utc).ToString("HH:mm", CultureInfo.InvariantCulture);
        return Ok(new
        {
            enabled = depth.Enabled,
            underlying = depth.Underlying,
            snapshotEverySeconds = depth.SnapshotEverySeconds,
            minIntervalMs = depth.MinIntervalMs,
            today,
            tradingDay = plan is not null,
            legs = plan?.Legs.Select(l =>
            {
                var record = state.Leg(today, l.Contract.SecurityId);
                return new
                {
                    symbol = l.Contract.Symbol,
                    segment = l.Contract.Segment,
                    securityId = l.Contract.SecurityId,
                    expiry = l.Contract.Expiry,
                    fromIst = Ist(l.FromUtc),
                    untilIst = Ist(l.UntilUtc),
                    starts = record.Starts,
                    running = record.Running,
                    done = record.Done,
                };
            }),
            warnings = plan?.Warnings ?? [],
            stoppedForToday = state.StoppedBecause(today),
            lastOutcome = state.LastOutcome,
            lastEndedUtc = state.LastEndedUtc,
            storedToday = new { symbol = counts.Symbol, rows = counts.Rows, firstUtc = counts.FirstUtc, lastUtc = counts.LastUtc },
            disk = chunks.Select(c => new
            {
                day = DateOnly.FromDateTime(c.DayStartUtc),
                compressed = c.Compressed,
                totalMb = Mb(c.TotalBytes),
                beforeCompressionMb = Mb(c.BeforeCompressionBytes),
                afterCompressionMb = Mb(c.AfterCompressionBytes),
            }),
        });

        static double? Mb(long? bytes) => bytes is { } b ? Math.Round(b / 1e6, 1) : null;
    }

    /// <summary>
    /// One instrument's depth for a time range: each side's book as it stood at
    /// <paramref name="from"/> (rebuilt from the snapshot before it, and whether
    /// every step checked out), then every stored row after it up to
    /// <paramref name="to"/> in order. Prices in rupees. A footprint chart reads
    /// one bar this way: the book at its open, and each change inside it.
    /// </summary>
    /// <param name="securityId">Dhan's id of the instrument; the last one recorded when left out.</param>
    /// <param name="from">ISO 8601 with a zone; a minute before <paramref name="to"/> when left out.</param>
    /// <param name="to">ISO 8601 with a zone; now when left out.</param>
    /// <param name="maxRows">At most this many rows (default 5,000, up to 50,000); <c>truncated</c> says when there were more.</param>
    [HttpGet("depth200/range")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Depth200Range(
        [FromServices] DhanDepth200Store store,
        [FromQuery] long? securityId,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int maxRows = 5000,
        CancellationToken cancellationToken = default)
    {
        var toUtc = (to ?? DateTimeOffset.UtcNow).UtcDateTime;
        var fromUtc = (from ?? to?.AddMinutes(-1) ?? DateTimeOffset.UtcNow.AddMinutes(-1)).UtcDateTime;
        if (fromUtc > toUtc) return BadRequest(new { message = "from is after to." });
        if (toUtc - fromUtc > TimeSpan.FromDays(1)) return BadRequest(new { message = "At most one day per read." });

        var id = securityId ?? await store.LatestSecurityIdAsync(cancellationToken);
        if (id is null) return NotFound(new { message = "No depth has been recorded yet." });

        var range = await store.ReadAsync(id.Value, fromUtc, toUtc, Math.Clamp(maxRows, 1, 50_000), cancellationToken);
        return Ok(new
        {
            securityId = range.SecurityId,
            symbol = range.Symbol,
            fromUtc = range.FromUtc,
            toUtc = range.ToUtc,
            book = new { bid = BookJson(range.Bid), ask = BookJson(range.Ask) },
            updates = range.Updates.Select(u => new
            {
                receivedUtc = u.ReceivedUtc,
                side = u.Side,
                kind = u.Kind,
                seq = u.Seq,
                connection = u.Connection,
                levels = u.PricesPaise.Select((p, i) => new[] { Rupees(p), u.Quantities[i], u.Orders[i] }),
                best = u.BestPricePaise is { } best ? Rupees(best) : (decimal?)null,
                bestQuantity = u.BestQuantity,
                edge = u.EdgePricePaise is { } edge ? Rupees(edge) : (decimal?)null,
                depth = u.Levels,
                totalQuantity = u.TotalQuantity,
                totalOrders = u.TotalOrders,
                note = u.Note,
                reason = u.ReasonCode,
            }),
            truncated = range.Truncated,
            nextFromUtc = range.Truncated && range.Updates.Count > 0 ? range.Updates[^1].ReceivedUtc : (DateTime?)null,
        });

        static decimal Rupees(int paise) => paise / 100m;

        static object? BookJson(DhanDepth200Book? book) => book is null ? null : new
        {
            snapshotUtc = book.SnapshotUtc,
            throughUtc = book.ThroughUtc,
            changesApplied = book.ChangesApplied,
            verified = book.Verified,
            problem = book.Problem,
            levels = book.BestFirst().Select(l => new[] { Rupees(l.PricePaise), l.Quantity, l.Orders }),
        };
    }

    /// <summary>
    /// The depth recorder's rows, a couple of seconds' worth at a time. A batch
    /// that does not validate is refused whole; one posted again stores nothing new.
    /// </summary>
    [HttpPost("depth200/rows")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    [RequestSizeLimit(32 * 1024 * 1024)]
    public async Task<IActionResult> Depth200Rows([FromBody] DhanDepth200Batch? batch, [FromServices] DhanDepth200Store store, CancellationToken cancellationToken)
    {
        if (batch is null) return BadRequest(new { message = "No batch." });
        try
        {
            return Ok(new { stored = await store.StoreAsync(batch, cancellationToken) });
        }
        catch (DhanDepth200BatchException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// The trades recorder: whether it is on, today's plan (which contract, when,
    /// how many starts), what its last process did, what today has stored per
    /// contract with how much of its volume has a price and how much came several
    /// trades to a packet, and the table's size on disk by day.
    /// </summary>
    [HttpGet("trades")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> TradesStatus(
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] IMarketSessionService sessions,
        [FromServices] DhanDepth200Contracts contracts,
        [FromServices] DhanTradesState state,
        [FromServices] DhanTradesStore store,
        CancellationToken cancellationToken)
    {
        var trades = settings.CurrentValue.Trades;
        var today = AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow);
        var plan = await AlgoTrading.Api.Services.DhanTradesScheduler.PlanForAsync(sessions, contracts, trades.Underlying, today, cancellationToken);
        var stored = await store.CountsAsync(today, cancellationToken);
        var chunks = await store.ChunkSizesAsync(cancellationToken);

        static string Ist(DateTime utc) => AlgoTrading.Infrastructure.Services.IstTime.ToIst(utc).ToString("HH:mm", CultureInfo.InvariantCulture);
        return Ok(new
        {
            enabled = trades.Enabled,
            underlying = trades.Underlying,
            today,
            tradingDay = plan is not null,
            legs = plan?.Legs.Select(l =>
            {
                var record = state.Leg(today, l.Contract.SecurityId);
                return new
                {
                    symbol = l.Contract.Symbol,
                    segment = l.Contract.Segment,
                    securityId = l.Contract.SecurityId,
                    expiry = l.Contract.Expiry,
                    fromIst = Ist(l.FromUtc),
                    untilIst = Ist(l.UntilUtc),
                    starts = record.Starts,
                    running = record.Running,
                    done = record.Done,
                };
            }),
            warnings = plan?.Warnings ?? [],
            stoppedForToday = state.StoppedBecause(today),
            lastOutcome = state.LastOutcome,
            lastEndedUtc = state.LastEndedUtc,
            storedToday = stored.Select(c => new
            {
                symbol = c.Symbol,
                securityId = c.SecurityId,
                rows = c.Rows,
                firstUtc = c.FirstUtc,
                lastUtc = c.LastUtc,
                dayVolume = c.LastVolume,
                volumePlaced = c.VolumePlaced,
                placedShare = Share(c.VolumePlaced, c.LastVolume),
                mergedPackets = c.MergedPackets,
                mergedVolume = c.MergedVolume,
                mergedShare = Share(c.MergedVolume, c.VolumePlaced),
                unplacedTrades = c.UnplacedTrades,
            }),
            disk = chunks.Select(c => new
            {
                day = DateOnly.FromDateTime(c.DayStartUtc),
                compressed = c.Compressed,
                totalMb = Mb(c.TotalBytes),
                beforeCompressionMb = Mb(c.BeforeCompressionBytes),
                afterCompressionMb = Mb(c.AfterCompressionBytes),
            }),
        });

        static double? Mb(long? bytes) => bytes is { } b ? Math.Round(b / 1e6, 1) : null;
        static double? Share(long part, long? whole) => whole is > 0 ? Math.Round((double)part / whole.Value, 3) : null;
    }

    /// <summary>
    /// One instrument's trade rows for a time range, in the order they arrived,
    /// prices in rupees. A footprint chart reads one bar this way, beside the
    /// book from <c>depth200/range</c> over the same range.
    /// </summary>
    /// <param name="securityId">Dhan's id of the instrument; the last one recorded when left out.</param>
    /// <param name="from">ISO 8601 with a zone; a minute before <paramref name="to"/> when left out.</param>
    /// <param name="to">ISO 8601 with a zone; now when left out.</param>
    /// <param name="maxRows">At most this many rows (default 5,000, up to 50,000); <c>truncated</c> says when there were more.</param>
    [HttpGet("trades/range")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> TradesRange(
        [FromServices] DhanTradesStore store,
        [FromQuery] long? securityId,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int maxRows = 5000,
        CancellationToken cancellationToken = default)
    {
        var toUtc = (to ?? DateTimeOffset.UtcNow).UtcDateTime;
        var fromUtc = (from ?? to?.AddMinutes(-1) ?? DateTimeOffset.UtcNow.AddMinutes(-1)).UtcDateTime;
        if (fromUtc > toUtc) return BadRequest(new { message = "from is after to." });
        if (toUtc - fromUtc > TimeSpan.FromDays(1)) return BadRequest(new { message = "At most one day per read." });

        var id = securityId ?? await store.LatestSecurityIdAsync(cancellationToken);
        if (id is null) return NotFound(new { message = "No trades have been recorded yet." });

        var range = await store.ReadAsync(id.Value, fromUtc, toUtc, Math.Clamp(maxRows, 1, 50_000), cancellationToken);
        return Ok(new
        {
            securityId = range.SecurityId,
            symbol = range.Symbol,
            fromUtc = range.FromUtc,
            toUtc = range.ToUtc,
            rows = range.Rows.Select(p => new
            {
                receivedUtc = p.ReceivedUtc,
                kind = p.Kind,
                seq = p.Seq,
                connection = p.Connection,
                price = Rupees(p.LastPricePaise),
                quantity = p.LastQuantity,
                tradeUtc = p.TradeTimeUtc,
                tradeTime = p.TradeTimeRaw,
                volume = p.Volume,
                volumeDelta = p.VolumeDelta,
                bid = Rupees(p.BidPricePaise),
                bidQuantity = p.BidQuantity,
                ask = Rupees(p.AskPricePaise),
                askQuantity = p.AskQuantity,
                priorBid = Rupees(p.PriorBidPaise),
                priorAsk = Rupees(p.PriorAskPaise),
                avgPrice = Rupees(p.AvgPricePaise),
                totalBuyQuantity = p.TotalBuyQuantity,
                totalSellQuantity = p.TotalSellQuantity,
                code = p.ResponseCode,
                note = p.Note,
                reason = p.ReasonCode,
            }),
            truncated = range.Truncated,
            nextFromUtc = range.Truncated && range.Rows.Count > 0 ? range.Rows[^1].ReceivedUtc : (DateTime?)null,
        });

        static decimal? Rupees(int? paise) => paise is { } p ? p / 100m : null;
    }

    /// <summary>
    /// A footprint chart of one instrument's session, built from the trades
    /// recorder's rows on the server (<see cref="DhanFootprint"/>): for each bar
    /// its OHLC, the volume at each price row split into buyer- and
    /// seller-initiated, its delta and point of control; with how each side was
    /// decided, how much came several trades to a packet, how much has no price,
    /// the sessions that have rows, and whether today's recording is running.
    /// </summary>
    /// <param name="securityId">Dhan's id of the instrument; the one recorded last on the session when left out.</param>
    /// <param name="date">The IST session; today when neither it nor <paramref name="from"/> or <paramref name="to"/> is given.</param>
    /// <param name="from">Instead of a whole session, from this instant (ISO 8601 with a zone); its session's start when only <paramref name="to"/> is given.</param>
    /// <param name="to">Up to this instant; the end of the session when only <paramref name="from"/> is given. Both inside one IST day.</param>
    /// <param name="barMinutes">1, 3, 5 or 15.</param>
    /// <param name="step">The price row in rupees (0.05 to 100, whole paise); by bar size when left out (₹0.50 for 1 minute, ₹1 for 3 and 5, ₹2 for 15).</param>
    [HttpGet("trades/footprint")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> TradesFootprint(
        [FromServices] DhanTradesStore store,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] IMarketSessionService sessions,
        [FromServices] DhanDepth200Contracts contracts,
        [FromQuery] long? securityId,
        [FromQuery] DateOnly? date,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int barMinutes = 5,
        [FromQuery] decimal? step = null,
        CancellationToken cancellationToken = default)
    {
        if (!DhanFootprint.BarSizes.Contains(barMinutes))
            return BadRequest(new { message = $"barMinutes is one of {string.Join(", ", DhanFootprint.BarSizes)}." });
        int stepPaise;
        if (step is { } rupees)
        {
            var paise = rupees * 100m;
            if (paise != decimal.Truncate(paise) || paise < 1 || paise > DhanFootprint.MaxStepPaise)
                return BadRequest(new { message = "step is a price in rupees from 0.01 to 100, in whole paise." });
            stepPaise = (int)paise;
        }
        else
        {
            stepPaise = DhanFootprint.DefaultStepPaise(barMinutes);
        }

        var nowUtc = DateTime.UtcNow;
        var today = AlgoTrading.Infrastructure.Services.IstTime.DateOf(nowUtc);
        DateOnly session;
        DateTime fromUtc, toUtc;
        if (from is not null || to is not null)
        {
            if (date is not null) return BadRequest(new { message = "Give date, or from and to, not both." });
            session = AlgoTrading.Infrastructure.Services.IstTime.DateOf((from ?? to)!.Value.UtcDateTime);
            fromUtc = from?.UtcDateTime ?? AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(session);
            toUtc = to?.UtcDateTime ?? AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(session.AddDays(1));
            if (fromUtc >= toUtc) return BadRequest(new { message = "from is not before to." });
            if (toUtc > AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(session.AddDays(1))) return BadRequest(new { message = "from and to fall inside one IST day." });
        }
        else
        {
            session = date ?? today;
            fromUtc = AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(session);
            toUtc = AlgoTrading.Infrastructure.Services.IstTime.StartOfDayUtc(session.AddDays(1));
        }

        var onDay = await store.ContractsOnAsync(session, cancellationToken);
        var id = securityId ?? onDay.FirstOrDefault()?.SecurityId;
        var symbol = onDay.FirstOrDefault(c => c.SecurityId == id)?.Symbol;

        var fo = sessions.GetSessionInfo(AlgoTrading.Infrastructure.Services.IstTime.MiddayUtc(session), "NSE", "FO");
        var options = new DhanFootprintOptions(barMinutes, stepPaise, fromUtc, toUtc, fo.IsTradingDay ? fo.SessionOpenUtc : null);
        var (rows, truncated) = id is { } instrument
            ? await store.FootprintRowsAsync(instrument, session, toUtc, cancellationToken)
            : ([], false);
        var footprint = DhanFootprint.Build(rows, options);
        var t = footprint.Totals;

        // Today's plan says whether the recorder is on now (the page refreshes
        // while it is) and, before it starts, when it will.
        var trades = settings.CurrentValue.Trades;
        var plan = session == today
            ? await AlgoTrading.Api.Services.DhanTradesScheduler.PlanForAsync(sessions, contracts, trades.Underlying, today, cancellationToken)
            : null;
        bool recordingNow = trades.Enabled && plan is not null && plan.Legs.Any(l => l.FromUtc <= nowUtc && nowUtc < l.UntilUtc);
        var days = await store.SessionsAsync(cancellationToken: cancellationToken);

        static string Ist(DateTime utc) => AlgoTrading.Infrastructure.Services.IstTime.ToIst(utc).ToString("HH:mm", CultureInfo.InvariantCulture);
        return Ok(new
        {
            securityId = id,
            symbol,
            session,
            fromUtc,
            toUtc,
            barMinutes,
            step = stepPaise / 100m,
            tick = Rupees(t.TickPaise),
            asOfUtc = t.LastUtc,
            truncated,
            recorder = new
            {
                enabled = trades.Enabled,
                recordingNow,
                tradingDay = session == today ? plan is not null : (bool?)null,
                legs = plan?.Legs.Select(l => new { symbol = l.Contract.Symbol, securityId = l.Contract.SecurityId, fromIst = Ist(l.FromUtc), untilIst = Ist(l.UntilUtc) }),
            },
            sessions = days,
            contracts = onDay.Select(c => new { securityId = c.SecurityId, symbol = c.Symbol, firstUtc = c.FirstUtc, lastUtc = c.LastUtc, rows = c.Rows }),
            totals = new
            {
                volume = t.Placed + t.Unplaced,
                placed = t.Placed,
                placedShare = Share(t.Placed, t.Placed + t.Unplaced),
                unplaced = t.Unplaced,
                unplacedAtStart = t.UnplacedAtStart,
                buy = t.Buy,
                sell = t.Sell,
                unknown = t.Unknown,
                delta = t.Buy - t.Sell,
                byQuote = t.ByQuote,
                byTick = t.ByTick,
                auction = t.Auction,
                undecided = t.Undecided,
                packets = t.Packets,
                mergedPackets = t.MergedPackets,
                mergedVolume = t.MergedVolume,
                mergedShare = Share(t.MergedVolume, t.Placed),
                dayVolume = t.DayVolume,
                firstUtc = t.FirstUtc,
                lastUtc = t.LastUtc,
            },
            bars = footprint.Bars.Select(b => new
            {
                startUtc = b.StartUtc,
                open = b.OpenPaise / 100m,
                high = b.HighPaise / 100m,
                low = b.LowPaise / 100m,
                close = b.ClosePaise / 100m,
                volume = b.Volume,
                buy = b.Buy,
                sell = b.Sell,
                unknown = b.Unknown,
                delta = b.Delta,
                poc = b.PocPaise / 100m,
                packets = b.Packets,
                mergedPackets = b.MergedPackets,
                mergedVolume = b.MergedVolume,
                levels = b.Levels.Select(l => new { price = l.PricePaise / 100m, buy = l.Buy, sell = l.Sell, unknown = l.Unknown }),
            }),
        });

        static decimal? Rupees(int? paise) => paise is { } p ? p / 100m : null;
        static double? Share(long part, long whole) => whole > 0 ? Math.Round((double)part / whole, 4) : null;
    }

    /// <summary>
    /// The trades recorder's rows, a couple of seconds' worth at a time. A batch
    /// that does not validate is refused whole; one posted again stores nothing new.
    /// </summary>
    [HttpPost("trades/rows")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    [RequestSizeLimit(8 * 1024 * 1024)]
    public async Task<IActionResult> TradesRows([FromBody] DhanTradesBatch? batch, [FromServices] DhanTradesStore store, CancellationToken cancellationToken)
    {
        if (batch is null) return BadRequest(new { message = "No batch." });
        try
        {
            return Ok(new { stored = await store.StoreAsync(batch, cancellationToken) });
        }
        catch (DhanTradesBatchException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// The US stocks recorder: whether it is on, tonight's US session and window (in
    /// IST and New York time, the holiday or early close if any), the listings it
    /// records and those Dhan does not list, its starts and last outcome, what the
    /// night has stored, and the bars table's size on disk by day.
    /// </summary>
    [HttpGet("global")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> GlobalStatus(
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromServices] DhanGlobalState state,
        [FromServices] DhanGlobalUniverseSource universe,
        [FromServices] DhanGlobalStore store,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var window = DhanGlobalSchedule.WindowAt(now);
        var nyToday = UsEquityCalendar.NewYorkDate(now);
        var session = window?.Session.Date ?? nyToday;
        var night = state.Night(session);
        var listings = await universe.BuildAsync(cancellationToken);
        var counts = await store.CountsAsync(session, cancellationToken);
        var chunks = await store.ChunkSizesAsync(cancellationToken);

        static string Ist(DateTime utc) => AlgoTrading.Infrastructure.Services.IstTime.ToIst(utc).ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        static string NewYork(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, UsEquityCalendar.NewYork).ToString("HH:mm", CultureInfo.InvariantCulture);
        return Ok(new
        {
            enabled = settings.CurrentValue.Global.Enabled,
            session,
            closedToday = window is null ? UsEquityCalendar.HolidayOn(nyToday) : null,
            window = window is null ? null : new
            {
                openIst = Ist(window.Session.OpenUtc),
                closeIst = Ist(window.Session.CloseUtc),
                openNewYork = NewYork(window.Session.OpenUtc),
                closeNewYork = NewYork(window.Session.CloseUtc),
                earlyClose = window.Session.EarlyClose,
                connectIst = Ist(window.ConnectUtc),
                disconnectIst = Ist(window.DisconnectUtc),
            },
            listings = listings.Instruments.Select(i => new { ticker = i.Pick.Ticker, securityId = i.SecurityId, role = i.Pick.Role, exchange = i.Exchange }),
            notListedByDhan = listings.NotListed.Select(p => p.Ticker),
            listProblem = listings.Problem,
            starts = night.Starts,
            running = night.Running,
            stoppedForTonight = night.Stopped,
            lastOutcome = state.LastOutcome,
            lastEndedUtc = state.LastEndedUtc,
            stored = new { bars = counts.Bars, listings = counts.Listings, sessions = counts.Sessions, firstBarUtc = counts.FirstBarUtc, lastBarUtc = counts.LastBarUtc },
            disk = chunks.Select(c => new
            {
                day = DateOnly.FromDateTime(c.DayStartUtc),
                compressed = c.Compressed,
                totalMb = Mb(c.TotalBytes),
                beforeCompressionMb = Mb(c.BeforeCompressionBytes),
                afterCompressionMb = Mb(c.AfterCompressionBytes),
            }),
        });

        static double? Mb(long? bytes) => bytes is { } b ? Math.Round(b / 1e6, 2) : null;
    }

    /// <summary>
    /// What the US stocks recorder subscribes: the catalogue's listings with the
    /// security ids from Dhan's US instrument list, and the ones it does not list.
    /// Read by the recorder as it starts.
    /// </summary>
    [HttpGet("global/instruments")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> GlobalInstruments([FromServices] DhanGlobalUniverseSource universe, CancellationToken cancellationToken)
    {
        var listings = await universe.BuildAsync(cancellationToken);
        return Ok(new
        {
            instruments = listings.Instruments.Select(i => new
            {
                ticker = i.Pick.Ticker,
                securityId = i.SecurityId,
                role = i.Pick.Role,
                name = i.Pick.Name,
                nseSymbol = i.Pick.NseSymbol,
                nseSharesPerUnit = i.Pick.NseSharesPerUnit,
                exchange = i.Exchange,
            }),
            notListed = listings.NotListed.Select(p => p.Ticker),
            readUtc = listings.MasterReadUtc,
            problem = listings.Problem,
        });
    }

    /// <summary>
    /// The US stocks recorder's closed minutes and the listings' sessions. A batch
    /// that does not validate is refused whole; one posted again changes nothing.
    /// </summary>
    [HttpPost("global/rows")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    [RequestSizeLimit(8 * 1024 * 1024)]
    public async Task<IActionResult> GlobalRows([FromBody] DhanGlobalBatch? batch, [FromServices] DhanGlobalStore store, CancellationToken cancellationToken)
    {
        if (batch is null) return BadRequest(new { message = "No batch." });
        try
        {
            var (bars, sessions) = await store.StoreAsync(batch, DateTime.UtcNow, cancellationToken);
            return Ok(new { bars, sessions });
        }
        catch (DhanGlobalBatchException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// A US session as recorded: every listing's session row (previous close, open,
    /// high, low, close, Dhan's own OHLC), and the minute bars of one listing.
    /// </summary>
    /// <param name="session">The New York date; the latest recorded when left out.</param>
    /// <param name="ticker">The listing whose minute bars to return ("SPY"); none when left out.</param>
    [HttpGet("global/session")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> GlobalSession(
        [FromServices] DhanGlobalStore store,
        [FromQuery] DateOnly? session,
        [FromQuery] string? ticker,
        CancellationToken cancellationToken)
    {
        var day = session ?? await store.LatestSessionAsync(UsEquityCalendar.NewYorkDate(DateTime.UtcNow), cancellationToken);
        if (day is null) return NotFound(new { message = "No US session has been recorded yet." });

        var rows = await store.SessionsAsync(day.Value, cancellationToken);
        var bars = string.IsNullOrWhiteSpace(ticker) ? [] : await store.BarsAsync(ticker, day.Value, cancellationToken);
        return Ok(new
        {
            session = day.Value,
            listings = rows.Select(r => new
            {
                ticker = r.Ticker,
                securityId = r.SecurityId,
                role = r.Role,
                nseSymbol = r.NseSymbol,
                nseSharesPerUnit = r.NseSharesPerUnit,
                prevClose = r.PrevClose,
                open = r.Open,
                high = r.High,
                low = r.Low,
                close = r.Close,
                changePercent = r.Close is { } c && r.PrevClose is > 0 ? DhanGlobalOvernight.Percent(c, r.PrevClose.Value) : (decimal?)null,
                firstTradeUtc = r.FirstTradeUtc,
                lastTradeUtc = r.LastTradeUtc,
                dayVolume = r.DayVolume,
                dhan = new { open = r.DhanOpen, high = r.DhanHigh, low = r.DhanLow, close = r.DhanClose, receivedUtc = r.DhanOhlcReceivedUtc },
                upperCircuit = r.UpperCircuit,
                lowerCircuit = r.LowerCircuit,
                high52Week = r.High52Week,
                low52Week = r.Low52Week,
                tradeTimeReading = r.TradeTimeReading,
            }),
            ticker = string.IsNullOrWhiteSpace(ticker) ? null : ticker.Trim().ToUpperInvariant(),
            bars = bars.Select(b => new
            {
                barStartUtc = b.BarStartUtc,
                open = b.Open,
                high = b.High,
                low = b.Low,
                close = b.Close,
                dayVolume = b.DayVolume,
                updates = b.Updates,
                lastTradeUtc = b.LastTradeUtc,
                lastReceivedUtc = b.LastReceivedUtc,
            }),
        });
    }

    /// <summary>
    /// The night's US moves against the NSE close, and the line the 08:45 morning job
    /// and Ira's 09:10 briefing say. <c>text</c> is null (and <c>moves</c> empty) when
    /// there is nothing new since NSE's last close: the briefing then says nothing.
    /// </summary>
    [HttpGet("global/overnight")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> GlobalOvernight([FromServices] AlgoTrading.Api.Services.DhanGlobalOvernightReader reader, CancellationToken cancellationToken)
    {
        var view = await reader.LatestAsync(DateTime.UtcNow, cancellationToken);
        if (view is null) return Ok(new { session = (DateOnly?)null, text = (string?)null, brief = (string?)null, moves = Array.Empty<object>() });
        return Ok(new
        {
            session = view.Session,
            sessionCloseUtc = view.SessionCloseUtc,
            text = view.Text,
            brief = view.Brief,
            moves = view.Moves.Select(m => new
            {
                ticker = m.Ticker,
                name = m.Name,
                role = m.Role,
                close = m.Close,
                prevClose = m.PrevClose,
                changePercent = m.ChangePercent,
                nse = m.Nse is null ? null : new { symbol = m.Nse.Symbol, day = m.Nse.Day, close = m.Nse.Close, previousClose = m.Nse.PreviousClose },
                nseChangePercent = m.NseChangePercent,
                usdInr = m.UsdInr,
                impliedInr = m.ImpliedInr,
                impliedVsNsePercent = m.ImpliedVsNsePercent,
            }),
        });
    }

    /// <summary>
    /// The latest Dhan headlines recorded, newest first, each with why the owner
    /// hears about it (watchlist, F&amp;O, index) or null when he does not.
    /// </summary>
    [HttpGet("news")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> News(
        [FromServices] AlgoTrading.Infrastructure.Persistence.TradingDbContext db,
        [FromServices] DhanWatchedStocks watched,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var items = await db.DhanNewsItems.AsNoTracking().OrderByDescending(n => n.Id).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken);
        var scope = await watched.BuildAsync(AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow), cancellationToken);
        return Ok(new
        {
            enabled = settings.CurrentValue.News.Enabled,
            items = items.Select(n => new
            {
                n.Id, n.FirstSeenUtc, n.PublishedUtc, n.Title, n.Summary, n.Sentiment, n.Category, n.SubCategory,
                n.StockName, n.Symbol, n.Isin, n.NseSecurityId, n.BseScripCode,
                heardAs = DhanNewsRelevance.Tag(n, scope),
            }),
        });
    }

    /// <summary>The latest movers snapshot, by query and rank.</summary>
    [HttpGet("movers")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> Movers(
        [FromServices] AlgoTrading.Infrastructure.Persistence.TradingDbContext db,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        CancellationToken cancellationToken)
    {
        var latest = await db.DhanMarketMovers.MaxAsync(m => (DateTime?)m.SnapshotUtc, cancellationToken);
        var rows = latest is null
            ? []
            : await db.DhanMarketMovers.AsNoTracking().Where(m => m.SnapshotUtc == latest).OrderBy(m => m.Query).ThenBy(m => m.Rank).ToListAsync(cancellationToken);
        return Ok(new
        {
            enabled = settings.CurrentValue.Movers.Enabled,
            snapshotUtc = latest,
            queries = rows.GroupBy(r => r.Query).Select(g => new { query = g.Key, rows = g }),
        });
    }

    /// <summary>
    /// Dhan's technical indicators for an NSE share or an index, now: SMA and EMA 5 to 200,
    /// RSI 14, the MACD histogram, Stochastic, Stochastic RSI, ATR 14, ADX 14, the Ultimate
    /// Oscillator, ROC, Williams %R, and classic, Fibonacci and Camarilla pivots. Each
    /// indicator carries Dhan's identifier, what it is, its parameters, the scale its value
    /// is on and Dhan's own reading ("Bullish", "Oversold"). Values are Dhan's, as of its
    /// latest closed candle; one call to Dhan per symbol and interval at most every 30 s
    /// (1-minute) to 10 min (daily), within a daily ceiling. Needs a Dhan session, not the
    /// cross-check's switch. Open to the Service account as well as admins.
    /// </summary>
    /// <param name="symbol">"NSE:RELIANCE-EQ", "RELIANCE", "NSE:NIFTY50-INDEX", "NIFTY" or "BANKNIFTY".</param>
    /// <param name="interval">"D" (daily, the default), "1", "5" or "15" (minutes).</param>
    [HttpGet("technical")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> Technical(
        [FromServices] DhanTechnicalReader reader,
        [FromQuery] string? symbol,
        [FromQuery] string? interval,
        CancellationToken cancellationToken)
    {
        try
        {
            string timeframe = DhanTechnicalTimeframe.Parse(interval);
            var resolved = await reader.ResolveAsync(symbol, cancellationToken);
            var lookup = await reader.GetAsync(resolved, timeframe, cancellationToken);
            return Ok(AlgoTrading.Api.Services.DhanTechnicalView.Build(lookup));
        }
        catch (DhanTechnicalSymbolException ex) when (ex.NotFound)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DhanTechnicalBudgetException ex)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = ex.Message });
        }
        catch (Exception ex) when (ex is ArgumentException or DhanApiException or HttpRequestException)
        {
            return Failure(ex);
        }
    }

    /// <summary>
    /// A day's cross-check of the desk's indicators against Dhan's (the latest day stored when
    /// none is named): each symbol and candle length with its verdict, the candle it was
    /// judged on, where the desk's candles came from, and every value with its tolerance.
    /// </summary>
    /// <param name="day">yyyy-MM-dd, IST.</param>
    [HttpGet("technical/cross-check")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> TechnicalCrossCheck(
        [FromServices] AlgoTrading.Infrastructure.Persistence.TradingDbContext db,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromQuery] string? day,
        CancellationToken cancellationToken)
    {
        DateOnly? wanted = null;
        if (!string.IsNullOrWhiteSpace(day))
        {
            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return BadRequest(new { message = "day must be yyyy-MM-dd." });
            wanted = parsed;
        }

        wanted ??= await db.DhanTechnicalChecks.MaxAsync(c => (DateOnly?)c.CheckDay, cancellationToken);
        var rows = wanted is null
            ? []
            : await db.DhanTechnicalChecks.AsNoTracking().Where(c => c.CheckDay == wanted).OrderBy(c => c.Id).ToListAsync(cancellationToken);
        return Ok(CrossCheckView(wanted, rows, settings.CurrentValue.Technical.Enabled, alert: null));
    }

    /// <summary>
    /// Runs the cross-check now and stores it, replacing that day's rows: today once the
    /// session is over, else the last trading day. Refused (409) from the open until 30
    /// minutes after the derivatives close, while Dhan's intraday values still move. Sends
    /// no alert; the answer's <c>alert</c> is the text the scheduled run would send.
    /// Works with the schedule off. About 14 Technical Data calls, plus history only where
    /// the candle store is short.
    /// </summary>
    [HttpPost("technical/cross-check")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> RunTechnicalCrossCheck(
        [FromServices] DhanTechnicalCrossCheck check,
        [FromServices] IMarketSessionService sessions,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var today = AlgoTrading.Infrastructure.Services.IstTime.DateOf(now);
        var session = sessions.GetSessionInfo(AlgoTrading.Infrastructure.Services.IstTime.MiddayUtc(today), "NSE", "FO");
        if (DhanTechnicalSchedule.InSession(now, session.IsTradingDay, session.SessionOpenUtc, session.SessionCloseUtc))
        {
            var from = AlgoTrading.Infrastructure.Services.IstTime.ToIst(session.SessionCloseUtc + DhanTechnicalSchedule.AfterClose);
            return Conflict(new { message = $"Not now: Dhan's intraday values still move until the session is over. Run it after {from.ToString("HH:mm", CultureInfo.InvariantCulture)} IST." });
        }

        bool IsTradingDay(DateOnly d) => sessions.GetSessionInfo(AlgoTrading.Infrastructure.Services.IstTime.MiddayUtc(d), "NSE", "FO").IsTradingDay;
        var day = DhanTechnicalSchedule.LastClosedDay(now, IsTradingDay, session.SessionCloseUtc);
        try
        {
            var report = await check.RunAsync(day, now, cancellationToken);
            return Ok(CrossCheckView(day, report.Rows, settings.CurrentValue.Technical.Enabled, report.AlertText));
        }
        catch (DhanApiException ex)
        {
            return Failure(ex);
        }
    }

    /// <summary>
    /// An F&amp;O stock's fundamentals from Dhan's Company Info: the latest weekly snapshot in
    /// full (market cap, sector, PE, PB, ROE, ROCE, debt, dividend, and the promoter, FII,
    /// DII and public holding with the quarter's change), and its history, newest first.
    /// Read from the store, no call to Dhan. Open to the Service account as well as admins.
    /// </summary>
    /// <param name="symbol">"RELIANCE" or "NSE:RELIANCE-EQ".</param>
    /// <param name="weeks">How many weeks of history, 52 by default.</param>
    [HttpGet("company-info")]
    [Authorize(Roles = $"{UserRoles.Admin},{UserRoles.Service}")]
    public async Task<IActionResult> CompanyInfo(
        [FromServices] AlgoTrading.Infrastructure.Persistence.TradingDbContext db,
        [FromServices] IOptionsMonitor<DhanSettings> settings,
        [FromQuery] string? symbol,
        [FromQuery] int weeks = 52,
        CancellationToken cancellationToken = default)
    {
        string? name;
        try
        {
            name = DhanFnoStocks.NameOf(DhanTechnicalSymbols.Canonical(symbol));
        }
        catch (DhanTechnicalSymbolException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        if (name is null) return BadRequest(new { message = "Company Info is for NSE shares: RELIANCE or NSE:RELIANCE-EQ." });

        var rows = await db.DhanCompanyInfo.AsNoTracking()
            .Where(c => c.Symbol == name)
            .OrderByDescending(c => c.WeekOf)
            .Take(Math.Clamp(weeks, 1, 520))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return NotFound(new
            {
                message = $"No Company Info is stored for {name}. It is recorded each Saturday for the F&O stocks only" +
                          (settings.CurrentValue.CompanyInfo.Enabled ? "." : ", and the weekly snapshot is off (DHAN_COMPANY_INFO_ENABLED)."),
            });
        }

        var latest = rows[0];
        using var raw = JsonDocument.Parse(string.IsNullOrWhiteSpace(latest.RawJson) ? "{}" : latest.RawJson);
        return Ok(new
        {
            symbol = name,
            platformSymbol = DhanFnoStocks.EquitySymbol(name),
            source = "Dhan Company Info (POST /v2/data/companyinfo), a snapshot of every F&O stock each Saturday",
            units = "marketCapCr and ebitdaCr in ₹ crore; eps, bookValue and the 52-week range in ₹; *Percent in percent; *ChangePoints in percentage points against the previous quarter",
            latest = new
            {
                weekOf = latest.WeekOf,
                takenUtc = latest.TakenUtc,
                dhanSecurityId = latest.SecurityId,
                overview = new
                {
                    marketCapCr = latest.MarketCapCr,
                    sector = latest.Sector,
                    industry = latest.Industry,
                    eps = latest.Eps,
                    ebitdaCr = latest.EbitdaCr,
                    bookValue = latest.BookValue,
                    dividendYieldPercent = latest.DividendYield,
                    high52Week = latest.High52Week,
                    low52Week = latest.Low52Week,
                },
                ratios = new
                {
                    pe = latest.PeRatio,
                    pb = latest.PbRatio,
                    peToSectorPe = latest.PeToSectorPe,
                    debtToEquity = latest.DebtToEquity,
                    roePercent = latest.Roe,
                    rocePercent = latest.Roce,
                },
                shareholding = new
                {
                    quarter = latest.ReportingPeriod.Length > 0 ? latest.ReportingPeriod : null,
                    promoterPercent = latest.PromoterHolding,
                    fiiPercent = latest.FiiHolding,
                    fiiChangePoints = latest.FiiHoldingChange,
                    diiPercent = latest.DiiHolding,
                    diiChangePoints = latest.DiiHoldingChange,
                    publicPercent = latest.PublicHolding,
                },
                // Dhan's answer as stored: the industry averages (INDUSTRY_PB_RATIO, …) are only here.
                dhan = raw.RootElement.Clone(),
            },
            history = rows.Select(r => new
            {
                weekOf = r.WeekOf,
                marketCapCr = r.MarketCapCr,
                pe = r.PeRatio,
                pb = r.PbRatio,
                roePercent = r.Roe,
                rocePercent = r.Roce,
                debtToEquity = r.DebtToEquity,
                dividendYieldPercent = r.DividendYield,
                promoterPercent = r.PromoterHolding,
                fiiPercent = r.FiiHolding,
                fiiChangePoints = r.FiiHoldingChange,
                diiPercent = r.DiiHolding,
                diiChangePoints = r.DiiHoldingChange,
                publicPercent = r.PublicHolding,
                quarter = r.ReportingPeriod.Length > 0 ? r.ReportingPeriod : null,
            }),
        });
    }

    /// <summary>An expired options import. Offsets as [-3,…,3] or "-3..3"; types default to CE and PE.</summary>
    public sealed record OptionHistoryImportRequest(
        string? Underlying,
        string? From,
        string? To,
        System.Text.Json.JsonElement? StrikeOffsets,
        IReadOnlyList<string>? OptionTypes,
        string? ExpiryFlag,
        int? ExpiryCode,
        string? Interval);

    /// <summary>
    /// Queues an import of Dhan's expired options history into option_history_bars
    /// and answers at once with the job id. Windows already stored
    /// are skipped, so posting the same import again resumes it.
    /// </summary>
    [HttpPost("option-history/import")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public IActionResult ImportOptionHistory(
        [FromBody] OptionHistoryImportRequest? request,
        [FromServices] DhanOptionHistoryJobs jobs)
    {
        if (request is null) return BadRequest(new { message = "A JSON body is required." });

        DhanOptionHistoryRequest validated;
        try
        {
            var todayIst = AlgoTrading.Infrastructure.Services.IstTime.DateOf(DateTime.UtcNow);
            validated = DhanOptionHistoryRequest.Create(
                request.Underlying, request.From, request.To, request.StrikeOffsets, request.OptionTypes,
                request.ExpiryFlag, request.ExpiryCode, request.Interval, todayIst);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return BadRequest(new { message = ex.Message });
        }

        var job = jobs.Enqueue(validated);
        int windows = DhanRollingOptions.Windows(validated.From, validated.To).Count * validated.Series.Count;
        return Accepted($"/api/Dhan/option-history/jobs/{job.Id}", new
        {
            jobId = job.Id,
            windows,
            // The most this can ask of Dhan: one request per window, before
            // skipping what is stored and what fell on no trading day.
            maxRequests = windows,
            job = job.View(),
        });
    }

    /// <summary>Every import this process has run or queued, newest first.</summary>
    [HttpGet("option-history/jobs")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public IActionResult OptionHistoryJobs([FromServices] DhanOptionHistoryJobs jobs) =>
        Ok(new { jobs = jobs.All().Select(j => j.View()) });

    /// <summary>One import's progress: windows done of total, rows, errors.</summary>
    [HttpGet("option-history/jobs/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public IActionResult OptionHistoryJob(Guid id, [FromServices] DhanOptionHistoryJobs jobs) =>
        jobs.Get(id) is { } job
            ? Ok(job.View())
            : NotFound(new { message = "No such import in this process. Jobs do not survive a restart; posting the import again resumes it." });

    /// <summary>Stops an import after the requests in flight.</summary>
    [HttpPost("option-history/jobs/{id:guid}/cancel")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public IActionResult CancelOptionHistoryJob(Guid id, [FromServices] DhanOptionHistoryJobs jobs)
    {
        if (jobs.Get(id) is not { } job) return NotFound(new { message = "No such import in this process." });
        if (!job.IsFinished) job.Cancellation.Cancel();
        return Ok(job.View());
    }

    /// <summary>
    /// The five-year backfill of the F&amp;O stocks' 1-minute candles and expired
    /// options: what it is doing, the window it has reached, rows stored, the
    /// requests it has used today against its share, the measured bytes per
    /// stored row, and the days left at that share.
    /// </summary>
    [HttpGet("stock-backfill")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public IActionResult StockBackfill(
        [FromServices] DhanStockBackfillState state,
        [FromServices] DhanRateGate gate,
        [FromServices] IOptionsMonitor<DhanSettings> settings)
    {
        var s = settings.CurrentValue;
        return Ok(new
        {
            enabled = s.StockBackfill.Enabled,
            quietIst = new { from = s.StockBackfill.QuietFromIst, until = s.StockBackfill.QuietUntilIst },
            archiveQuietIst = new { from = s.StockBackfill.ArchiveQuietFromIst, until = s.StockBackfill.ArchiveQuietUntilIst },
            progress = state.View(s.StockBackfill.RequestsPerDay, gate.Today(), s.DataRequestsPerDay),
        });
    }

    /// <summary>Pauses the backfill after the requests in flight, until resumed; kept across restarts.</summary>
    [HttpPost("stock-backfill/pause")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> PauseStockBackfill([FromServices] DhanStockBackfillStore store, CancellationToken cancellationToken)
    {
        await store.SetPausedAsync(true, $"paused by {User.Identity?.Name ?? "an admin"}", cancellationToken);
        return Ok(new { paused = true, message = "Stops after the units in flight; POST /api/Dhan/stock-backfill/resume to go on." });
    }

    /// <summary>Lets a paused backfill go on at its next check (within a minute), off-hours.</summary>
    [HttpPost("stock-backfill/resume")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> ResumeStockBackfill([FromServices] DhanStockBackfillStore store, CancellationToken cancellationToken)
    {
        await store.SetPausedAsync(false, $"resumed by {User.Identity?.Name ?? "an admin"}", cancellationToken);
        return Ok(new { paused = false });
    }

    /// <summary>
    /// What option_history_bars holds for an underlying: per series, the days
    /// stored as runs of consecutive weekdays, so any missing trading day (or
    /// holiday) shows as a break.
    /// </summary>
    [HttpGet("option-history/coverage")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<IActionResult> OptionHistoryCoverage(
        [FromQuery] string underlying,
        [FromServices] DhanOptionHistoryImporter importer,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(underlying)) return BadRequest(new { message = "underlying is required." });

        var rows = await importer.CoverageAsync(underlying, cancellationToken);
        string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var series = rows
            .GroupBy(r => (r.ExpiryFlag, r.ExpiryCode, r.Resolution, r.StrikeOffset, r.OptionType))
            .Select(g => new
            {
                expiryFlag = g.Key.ExpiryFlag,
                expiryCode = g.Key.ExpiryCode,
                resolution = g.Key.Resolution,
                strikeOffset = g.Key.StrikeOffset,
                optionType = g.Key.OptionType,
                days = g.Count(),
                bars = g.Sum(r => r.Bars),
                first = Day(g.Min(r => r.Day)),
                last = Day(g.Max(r => r.Day)),
                runs = DhanRollingOptions.Runs(g.Select(r => r.Day)).Select(run => new[] { Day(run.From), Day(run.To) }),
            })
            .ToList();

        return Ok(new
        {
            underlying = underlying.Trim().ToUpperInvariant(),
            series = series.Count,
            bars = series.Sum(s => s.bars),
            coverage = series,
        });
    }

    private object PollerView(DhanSettings settings) => new
    {
        enabled = _pollerState.Enabled,
        configuredEnabled = settings.ChainPoller.Enabled,
        intervalSeconds = settings.ChainPoller.IntervalSeconds,
        underlyings = settings.ChainPoller.UnderlyingList,
        // The expiry after the nearest, and the nearest monthly, of these, less
        // often; their outcomes apart from the nearest ones the strategies read.
        laterExpiryUnderlyings = settings.ChainPoller.LaterExpiryUnderlyingList,
        laterExpiryIntervalSeconds = settings.ChainPoller.LaterExpiryIntervalSeconds,
        lastRoundStartedUtc = _pollerState.LastRoundStartedUtc,
        lastRoundFinishedUtc = _pollerState.LastRoundFinishedUtc,
        outcomes = _pollerState.Outcomes,
        laterOutcomes = _pollerState.LaterOutcomes,
    };

    private static object CrossCheckView(DateOnly? day, IReadOnlyList<AlgoTrading.Domain.Entities.DhanTechnicalCheck> rows, bool enabled, string? alert)
    {
        var pairs = rows.GroupBy(r => (r.Symbol, r.Timeframe)).ToList();
        int Count(string status) => pairs.Count(p => p.First().Status == status);
        return new
        {
            enabled,
            day,
            checkedUtc = rows.Count > 0 ? rows.Max(r => r.CheckedUtc) : (DateTime?)null,
            summary = new
            {
                ok = Count(DhanTechnicalComparison.Ok),
                mismatch = Count(DhanTechnicalComparison.Mismatch),
                candles = Count(DhanTechnicalComparison.Candles),
                skipped = Count(DhanTechnicalComparison.Skipped),
            },
            tolerances = new
            {
                averages = $"{Percent(DhanTechnicalTolerance.AverageShare)} of the price (SMA 20, EMA 20, EMA 50)",
                macdHistogram = $"{Percent(DhanTechnicalTolerance.MacdShare)} of the price",
                rsiDailyPoints = DhanTechnicalTolerance.RsiDailyPoints,
                rsiIntradayPoints = DhanTechnicalTolerance.RsiIntradayPoints,
                minCandles = DhanTechnicalTolerance.MinCandles,
                maxLagCandles = DhanTechnicalTolerance.MaxLag,
            },
            alert,
            checks = pairs.Select(p =>
            {
                var first = p.First();
                return new
                {
                    symbol = first.Symbol,
                    name = DhanTechnicalSymbols.Display(first.Symbol),
                    timeframe = first.Timeframe,
                    status = first.Status,
                    lag = first.Lag,
                    candleUtc = first.CandleUtc,
                    candlesRead = first.CandlesRead,
                    candleSource = first.CandleSource,
                    note = first.Note,
                    indicators = p.Select(r => new { indicator = r.Indicator, ours = r.Ours, dhan = r.Dhan, difference = r.Difference, tolerance = r.Tolerance, within = r.Within }),
                };
            }),
        };
    }

    private static string Percent(double share) => (share * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private IActionResult Failure(Exception ex) => ex switch
    {
        NotSupportedException or ArgumentException => BadRequest(new { message = ex.Message }),
        // Never 401 here: the console reads 401 as "your own session expired".
        _ => StatusCode(StatusCodes.Status502BadGateway, new { message = ex.Message }),
    };

    private static object? Side(DhanChainSide? s) => s is null ? null : new
    {
        securityId = s.SecurityId,
        lastPrice = s.LastPrice,
        previousClose = s.PreviousClose,
        averagePrice = s.AveragePrice,
        bid = s.Bid,
        bidQuantity = s.BidQuantity,
        ask = s.Ask,
        askQuantity = s.AskQuantity,
        openInterest = s.OpenInterest,
        previousOpenInterest = s.PreviousOpenInterest,
        openInterestChange = s.OpenInterestChange,
        volume = s.Volume,
        previousVolume = s.PreviousVolume,
        impliedVolatility = s.ImpliedVolatility,
        greeks = s.Greeks is null ? null : new { delta = s.Greeks.Delta, theta = s.Greeks.Theta, gamma = s.Greeks.Gamma, vega = s.Greeks.Vega },
    };
}
