using AlgoTrading.Application.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>
/// The Dhan connector registers itself, the same way FYERS and TrueData do: a
/// vendor is its own folder plus this file, and the composition root never
/// learns what is inside it.
/// </summary>
public static class DhanRegistration
{
    public static IServiceCollection AddDhanProvider(
        this IServiceCollection services,
        IConfiguration configuration,
        ProviderCatalogSeed catalog,
        ProviderCredentialFallbacks credentialFallbacks)
    {
        var section = configuration.GetSection("Dhan");
        services.Configure<DhanSettings>(section);
        services.PostConfigure<DhanSettings>(s =>
        {
            // Environment variables as the fallback for the two values the
            // console cannot hold yet.
            if (string.IsNullOrWhiteSpace(s.ApiKey)) s.ApiKey = configuration["DHAN_API_KEY"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(s.AccessToken)) s.AccessToken = configuration["DHAN_ACCESS_TOKEN"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(s.Pin)) s.Pin = configuration["DHAN_PIN"] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(s.TotpSecret)) s.TotpSecret = configuration["DHAN_TOTP_SECRET"] ?? string.Empty;
            if (bool.TryParse(configuration["DHAN_CHAIN_POLLER_ENABLED"], out bool poll) && section.GetSection("ChainPoller")["Enabled"] is null)
                s.ChainPoller.Enabled = poll;
            if (bool.TryParse(configuration["DHAN_CAS_ENABLED"], out bool cas) && section.GetSection("Cas")["Enabled"] is null)
                s.Cas.Enabled = cas;
            if (bool.TryParse(configuration["DHAN_DEPTH200_ENABLED"], out bool depth) && section.GetSection("Depth200")["Enabled"] is null)
                s.Depth200.Enabled = depth;
            if (bool.TryParse(configuration["DHAN_TRADES_ENABLED"], out bool trades) && section.GetSection("Trades")["Enabled"] is null)
                s.Trades.Enabled = trades;
            if (bool.TryParse(configuration["DHAN_GLOBAL_ENABLED"], out bool global) && section.GetSection("Global")["Enabled"] is null)
                s.Global.Enabled = global;
            if (bool.TryParse(configuration["DHAN_NEWS_ENABLED"], out bool news) && section.GetSection("News")["Enabled"] is null)
                s.News.Enabled = news;
            if (bool.TryParse(configuration["DHAN_MOVERS_ENABLED"], out bool movers) && section.GetSection("Movers")["Enabled"] is null)
                s.Movers.Enabled = movers;
            if (bool.TryParse(configuration["DHAN_STOCK_CHAINS_ENABLED"], out bool stocks) && section.GetSection("StockChains")["Enabled"] is null)
                s.StockChains.Enabled = stocks;
            if (bool.TryParse(configuration["DHAN_TECHNICAL_ENABLED"], out bool technical) && section.GetSection("Technical")["Enabled"] is null)
                s.Technical.Enabled = technical;
            if (bool.TryParse(configuration["DHAN_COMPANY_INFO_ENABLED"], out bool companyInfo) && section.GetSection("CompanyInfo")["Enabled"] is null)
                s.CompanyInfo.Enabled = companyInfo;
            if (bool.TryParse(configuration["DHAN_STOCK_BACKFILL_ENABLED"], out bool backfill) && section.GetSection("StockBackfill")["Enabled"] is null)
                s.StockBackfill.Enabled = backfill;
            if (int.TryParse(configuration["DHAN_STOCK_BACKFILL_REQUESTS_PER_DAY"], out int perDay) && perDay > 0 && section.GetSection("StockBackfill")["RequestsPerDay"] is null)
                s.StockBackfill.RequestsPerDay = perDay;
        });

        catalog.Add(DhanProvider.Descriptor);

        // Credentials saved from the console win; this is the appsettings/.env
        // fallback. The two encrypted fields every connector has hold the Dhan
        // client id and the API secret; the API key sits in DhanSettings.
        var settings = new DhanSettings();
        credentialFallbacks.Add(
            DhanProvider.Key,
            section["ClientId"] ?? configuration["DHAN_CLIENT_ID"] ?? string.Empty,
            section["ApiSecret"] ?? configuration["DHAN_API_SECRET"] ?? string.Empty,
            redirectUri: section["RedirectUri"] ?? settings.RedirectUri);

        services.AddHttpClient(DhanProvider.Key, client => client.Timeout = TimeSpan.FromMinutes(2));

        // The PIN + TOTP call carries the PIN in its query string, so this
        // client logs no request lines at all, whatever the log level is set to.
        services.AddHttpClient(DhanLoginFlow.SignInClient, client => client.Timeout = TimeSpan.FromSeconds(30))
            .RemoveAllLoggers();

        // One pacing budget for the process: Dhan's limits are per account.
        services.AddSingleton<DhanRateGate>();

        services.AddScoped<DhanApiClient>();
        services.AddSingleton<DhanReferencePrices>();
        services.AddScoped<DhanReferencePriceReader>();
        services.AddScoped<DhanDayQuotes>();
        services.AddScoped<IMarketDataProvider, DhanMarketDataProvider>();

        // The daily browser sign-in: resolvable by name for the callback, and as
        // a login flow for the Connectors page's Connect button.
        services.AddScoped<DhanLoginFlow>();
        services.AddScoped<IProviderLoginFlow>(sp => sp.GetRequiredService<DhanLoginFlow>());

        // The same token without the browser, taken by the desk itself when the
        // PIN and TOTP secret are set (idle otherwise).
        services.AddSingleton<DhanAutoSignInState>();
        services.AddScoped<DhanAutoSignInService>();
        services.AddSingleton<DhanAutoSignInWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<DhanAutoSignInWorker>());

        // Not part of the market-data seam (that interface is bars), so they are
        // injected where they are wanted by name.
        services.AddScoped<DhanOptionChainClient>();
        services.AddScoped<DhanInstrumentImporter>();

        // The chain recorder (off unless Dhan:ChainPoller:Enabled, or started
        // today through the API) and what the live feed streams beyond the watchlist.
        services.AddSingleton<DhanChainPollerState>();
        services.AddScoped<DhanChainRecorder>();
        services.AddHostedService<DhanChainPoller>();

        // The F&O stocks' chains, asked for by the chain poller in what each of its
        // rounds leaves, and their contracts' minute bars after the close; both off
        // unless Dhan:StockChains:Enabled.
        services.AddSingleton<DhanStockChainState>();
        services.AddScoped<DhanStockChainRecorder>();
        services.AddSingleton<DhanStockBarState>();
        services.AddScoped<DhanStockOptionBarPuller>();
        services.AddHostedService<DhanStockOptionBarWorker>();
        services.AddSingleton<DhanUniverseCache>();
        services.AddScoped<DhanUniverseBuilder>();

        // The closing auction recorder's halves inside the API: what it subscribes
        // and where its packets go. The socket itself is a Python process the API
        // starts at 15:28 on trading days (DhanCasScheduler), off unless Dhan:Cas:Enabled.
        services.AddScoped<DhanCasUniverseBuilder>();
        services.AddScoped<DhanCasStore>();
        services.AddSingleton<DhanCasState>();

        // The 200-level depth recorder's halves inside the API: which contract it
        // records today and where its rows go. The socket is a Python process the
        // API starts at the open on trading days (DhanDepth200Scheduler), off
        // unless Dhan:Depth200:Enabled.
        services.AddScoped<DhanDepth200Contracts>();
        services.AddScoped<DhanDepth200Store>();
        services.AddSingleton<DhanDepth200State>();

        // The trades recorder's halves inside the API: where its rows go and its
        // day. It records the depth recorder's contract on the depth recorder's
        // legs (DhanDepth200Contracts, DhanTradesSchedule); the socket is a Python
        // process the API starts before the open on trading days
        // (DhanTradesScheduler), off unless Dhan:Trades:Enabled.
        services.AddScoped<DhanTradesStore>();
        services.AddSingleton<DhanTradesState>();

        // The US stocks recorder's halves inside the API: which listings it records
        // (Dhan's US instrument list, read at most every six hours) and where its bars
        // go. The socket is a Python process the API starts for each US session, at
        // night (DhanGlobalScheduler), off unless Dhan:Global:Enabled.
        services.AddSingleton<DhanGlobalUniverseSource>();
        services.AddScoped<DhanGlobalStore>();
        services.AddSingleton<DhanGlobalState>();

        // News headlines and market movers (₹999 plan), REST through the rate
        // gate; the hosted loops that call them are in the API, off unless
        // Dhan:News:Enabled / Dhan:Movers:Enabled.
        services.AddScoped<DhanNewsRecorder>();
        services.AddScoped<DhanMoversRecorder>();
        services.AddScoped<DhanWatchedStocks>();

        // Technical Data (₹999 plan): the read path behind GET /api/Dhan/technical, its
        // cache and daily ceiling (one per process: the quota is the account's), and the
        // daily cross-check of the desk's own indicators, run by a hosted loop in the API
        // and off unless Dhan:Technical:Enabled.
        services.AddSingleton(_ => new DhanTechnicalCache());
        services.AddScoped<DhanTechnicalReader>();
        services.AddScoped<DhanTechnicalCandles>();
        services.AddScoped<DhanTechnicalCrossCheck>();

        // Company Info: the weekly F&O snapshot, off unless Dhan:CompanyInfo:Enabled.
        services.AddScoped<DhanCompanyInfoRecorder>();

        // Expired options history: imports queued from the console, run in the
        // background one at a time, idle until one is posted.
        services.AddScoped<DhanOptionHistoryImporter>();
        services.AddSingleton<DhanOptionHistoryJobs>();
        services.AddHostedService<DhanOptionHistoryWorker>();

        // The evening's import of the day's index option minutes, through the same
        // queue, so the Strategy Lab's history stays current; off unless
        // Dhan:OptionHistoryDaily:Enabled.
        services.AddHostedService<DhanOptionHistoryDailyWorker>();

        // The five-year backfill of the F&O stocks' minutes and expired options:
        // off-hours, behind the desk's own calls at the rate gate, resumed from
        // system_settings after a restart; off unless Dhan:StockBackfill:Enabled.
        services.AddSingleton<DhanStockBackfillState>();
        services.AddScoped<DhanStockBackfillStore>();
        services.AddHostedService<DhanStockBackfillWorker>();

        return services;
    }
}
