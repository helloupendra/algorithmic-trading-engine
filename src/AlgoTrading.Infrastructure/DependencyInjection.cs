using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.UseCases.Auth;
using AlgoTrading.Application.UseCases.Instruments;
using AlgoTrading.Application.UseCases.LiveData;
using AlgoTrading.Application.UseCases.MarketData;
using AlgoTrading.Application.UseCases.Simulator;
using AlgoTrading.Contracts.MarketData;
using AlgoTrading.Application.Providers;
using AlgoTrading.Infrastructure.Ai;
using AlgoTrading.Infrastructure.Config;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers;
using AlgoTrading.Infrastructure.Providers.Angel;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Providers.Fyers;
using AlgoTrading.Infrastructure.Providers.Replay;
using AlgoTrading.Infrastructure.Providers.SimBroker;
using AlgoTrading.Infrastructure.Providers.TrueData;
using AlgoTrading.Infrastructure.Providers.Upstox;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AlgoTrading.Application.UseCases.Equities;

namespace AlgoTrading.Infrastructure;


using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Services;


/// <summary>
/// Extension methods for configuring infrastructure services in the dependency injection container.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registers database contexts, external broker clients, use cases, and repositories.
    /// </summary>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<RiskManagementSettings>(
            configuration.GetSection("RiskManagement"));

        // Capped pool (TradingDbConnectionString): one API must never be able
        // to take every Postgres connection, as two overlapping ones did on 28 Sep.
        var tradingDb = TradingDbConnectionString.WithPoolCap(configuration.GetConnectionString("TradingDb"));
        services.AddDbContext<TradingDbContext>(options =>
            options.UseNpgsql(tradingDb));

        services.AddScoped<IRiskManagementService, RiskManagementService>();
        services.AddSingleton<IRiskLimitsStore, RiskLimitsStore>();

        // Durable pids of the Python children (ingestor, runners), so a restarted
        // API can adopt or stop what the previous instance launched.
        services.AddScoped<IProcessSettingsStore, ProcessSettingsStore>();

        // Market intelligence (news RSS + day movers) — needs an HttpClient and
        // an in-memory cache so dashboard polling never hammers the sources.
        services.AddHttpClient(nameof(MarketIntelService));
        services.AddMemoryCache();
        services.AddScoped<IMarketIntelService, MarketIntelService>();

        // Hosted language models (the AI workspace): owner/admin only, see AiGateway.
        services.AddAi(configuration);

        // ---- Connectors -------------------------------------------------
        // Every vendor registers itself; this composition root never names one.
        // Which connector actually serves a job is a row in provider_bindings,
        // read at runtime by the router — not a compile-time binding.
        // The shipped adapters are fixed at build time; vendors an operator adds
        // live in data_vendors and are merged in per request by ProviderCatalog.
        var catalogSeed = new ProviderCatalogSeed();
        var credentialFallbacks = new ProviderCredentialFallbacks();
        services.AddSingleton(credentialFallbacks);
        services.AddSingleton(catalogSeed);
        services.AddScoped<IProviderCatalog, ProviderCatalog>();

        services.AddFyersProvider(configuration, catalogSeed, credentialFallbacks);
        services.AddTrueDataProvider(configuration, catalogSeed, credentialFallbacks);
        services.AddDhanProvider(configuration, catalogSeed, credentialFallbacks);
        services.AddAngelProvider(configuration, catalogSeed, credentialFallbacks);
        services.AddSimBrokerProvider(configuration, catalogSeed, credentialFallbacks);
        services.AddUpstoxProvider(configuration, catalogSeed, credentialFallbacks);
        services.AddReplayProvider(catalogSeed);

        // A user's own broker accounts, read only, for the Portfolio page: separate clients from the connectors above,
        // which are the platform's own account and the desk's feed.
        AlgoTrading.Infrastructure.Portfolio.PortfolioRegistration.AddPortfolioBrokers(services, configuration);

        services.AddScoped<IProviderRegistry, ProviderRegistry>();
        services.AddScoped<IProviderRouter, ProviderRouter>();
        services.AddScoped<ISymbolMapper, SymbolMapper>();

        services.AddScoped<IBrokerCredentialsProvider, DatabaseBrokerCredentialsProvider>();
        services.AddScoped<IMarketDataService, MarketDataService>();

        services.AddScoped<GenerateAccessTokenUseCase>();
        services.AddScoped<SyncHistoryUseCase>();
        services.AddScoped<GetStoredCandlesUseCase>();

        services.AddScoped<IBrokerSessionStore, DatabaseBrokerSessionStore>();

        services.AddScoped<ISymbolUniverseService, SymbolUniverseService>();
        services.AddScoped<EnsureHistoryCoverageUseCase>();

        services.AddScoped<IInstrumentImportService, LocalCsvInstrumentImportService>();
        services.AddScoped<ImportInstrumentsFromFileUseCase>();


        services.AddScoped<ILiveDataService, LiveDataService>();
        services.AddScoped<LiveBarDayFill>();

        services.AddScoped<GetWatchlistUseCase>();
        services.AddScoped<UpsertWatchlistItemUseCase>();
        services.AddScoped<RemoveWatchlistItemUseCase>();
        services.AddScoped<GetLatestQuoteUseCase>();
        services.AddScoped<GetAllLatestQuotesUseCase>();
        services.AddScoped<UpsertLiveQuoteUseCase>();

        services.AddScoped<UpsertHeartbeatUseCase>();
        services.AddScoped<GetIngestorStatusUseCase>();
        services.AddScoped<GetAllIngestorStatusesUseCase>();
        services.AddScoped<GetStaleQuotesUseCase>();

        services.AddScoped<UpsertLiveTickUseCase>();
        services.AddScoped<UpsertLiveTicksUseCase>();
        services.AddScoped<GetRecentTicksUseCase>();
        services.AddScoped<GetRecentBarsUseCase>();

        // The calendar is loaded once at startup (Program.cs) and after every
        // change, so session checks on the tick path stay in memory.
        services.AddSingleton<IMarketCalendar, MarketCalendar>();
        services.AddSingleton<IMarketSessionService, MarketSessionService>();

        // Market factors: NSE's evening files (participant OI, F&O bhavcopy, FII/DII),
        // GIFT Nifty and overseas markets, and the event calendar.
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MarketFactors.MarketFactorsSync.HttpClientName,
            AlgoTrading.Infrastructure.Services.MarketFactors.MarketFactorsSync.Configure);
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MarketFactors.GlobalCuesService.HttpClientName,
            AlgoTrading.Infrastructure.Services.MarketFactors.GlobalCuesService.Configure);
        services.AddSingleton<AlgoTrading.Infrastructure.Services.MarketFactors.MarketFactorsStatus>();
        services.AddSingleton<AlgoTrading.Infrastructure.Services.MarketFactors.GlobalCuesService>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketFactors.MarketFactorsSync>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketFactors.MarketFactorsQueries>();

        // Market intelligence: news, NSE filings, global cues and breadth, each
        // recorded with when the desk first knew it. One pacer spaces out every
        // request to NSE (these recorders, their backfills and the market-factor
        // sync above) to about one a second.
        services.Configure<AlgoTrading.Infrastructure.Services.MarketIntelligence.MarketIntelligenceOptions>(
            configuration.GetSection(AlgoTrading.Infrastructure.Services.MarketIntelligence.MarketIntelligenceOptions.SectionName));
        services.AddSingleton(_ => new AlgoTrading.Infrastructure.Services.MarketIntelligence.NseRequestPacer(TimeSpan.FromSeconds(1)));
        services.AddSingleton<AlgoTrading.Infrastructure.Services.MarketIntelligence.MarketIntelligenceStatus>();
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MarketIntelligence.NewsRecorder.HttpClientName,
            AlgoTrading.Infrastructure.Services.MarketIntelligence.NewsRecorder.Configure);
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MarketIntelligence.NseWebClient.HttpClientName,
                AlgoTrading.Infrastructure.Services.MarketIntelligence.NseWebClient.Configure)
            .ConfigurePrimaryHttpMessageHandler(AlgoTrading.Infrastructure.Services.MarketIntelligence.NseWebClient.CreateHandler);
        services.AddSingleton<AlgoTrading.Infrastructure.Services.MarketIntelligence.NseWebClient>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.NewsRecorder>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.CorporateFilingsRecorder>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.GlobalMarketsRecorder>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.BreadthRecorder>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.DailyBackfillRunner>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.MarketIntelligenceQueries>();
        // SEBI, NSE and BSE circulars for the Compliance Triage, once a day.
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MarketIntelligence.RegulatoryCircularsRecorder.HttpClientName,
            AlgoTrading.Infrastructure.Services.MarketIntelligence.RegulatoryCircularsRecorder.Configure);
        services.AddScoped<AlgoTrading.Infrastructure.Services.MarketIntelligence.RegulatoryCircularsRecorder>();

        // Mutual funds: AMFI's daily NAV file and its NAV history
        // (docs/modules/mutual_funds_module.md). Public files, no broker.
        services.Configure<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions>(
            configuration.GetSection(AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.SectionName));
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.HttpClientName,
                AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.Configure)
            .ConfigurePrimaryHttpMessageHandler(AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.CreateHandler);
        services.AddSingleton<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundStatus>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundStore>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundNavSync>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundHistory>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundQueries>();
        // The fund report (Phase 2): NSE total-return indices from niftyindices.com, AMFI's TER, the nightly
        // category ranking, and the report itself.
        services.AddHttpClient(AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.IndicesHttpClientName,
                AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.ConfigureIndices)
            .ConfigurePrimaryHttpMessageHandler(AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundsOptions.CreateHandler);
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundBenchmarkSync>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundTerSync>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundStatsJob>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundReports>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundExplorer>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.MutualFunds.MutualFundTypesService>();


        services.AddScoped<ISimulationService, SimulationService>();

        services.AddScoped<CreateSimulationRunUseCase>();
        services.AddScoped<GetSimulationRunUseCase>();
        services.AddScoped<GetSimulationRunsUseCase>();



        services.AddScoped<IReplayFeedProvider, ReplayFeedProvider>();
        services.AddScoped<ISimulationRunner, SimulationRunnerService>();

        services.AddScoped<StartSimulationRunUseCase>();


        services.AddScoped<IDerivativesInstrumentService, DerivativesInstrumentService>();

        // Expired index options for backtests: the exchange expiry calendar and the
        // stored Dhan history (option_history_bars).
        services.AddSingleton<AlgoTrading.Infrastructure.Services.OptionHistory.IndexOptionExpiryCalendar>();
        services.AddScoped<AlgoTrading.Infrastructure.Services.OptionHistory.IndexOptionHistory>();

        // Lot sizes: master value per contract, else the configured LotSizes table.
        services.AddSingleton(LotSizeOptions.FromConfiguration(configuration));
        services.AddScoped<ILotSizeResolver, LotSizeResolver>();

        // How live paper fills cross the spread, and how old a quote may be.
        services.Configure<PaperFillOptions>(configuration.GetSection(PaperFillOptions.SectionName));
        services.AddScoped<IPaperTradingService, PaperTradingService>();

        // The market replay's prices: in memory, read only by the recap runs of the replayed day.
        services.AddSingleton<IMarketReplayBook, MarketReplayBook>();

        services.AddScoped<CreateSimulationSignalUseCase>();
        services.AddScoped<GetSimulationSignalsUseCase>();
        services.AddScoped<GetPaperOrdersUseCase>();
        services.AddScoped<GetPaperPositionsUseCase>();
        services.AddScoped<GetSimulationPortfolioUseCase>();

        services.AddScoped<RefreshSimulationPortfolioUseCase>();
        services.AddScoped<GetSimulationEquityCurveUseCase>();
        services.AddScoped<GetSimulationPerformanceUseCase>();

        services.AddScoped<IExpiryResolverService, ExpiryResolverService>();
        services.AddScoped<IHistoricalCandleStore, HistoricalCandleStore>();
        services.AddScoped<IDailyCandleArchiveService, DailyCandleArchiveService>();
        // India VIX gaps, filled after the nightly archive (NightlyArchiveService).
        services.AddScoped<VixBackfillService>();
        services.AddScoped<IMarketPulseService, MarketPulseService>();
        services.AddScoped<IOptionHistoryBackfillService, OptionHistoryBackfillService>();

        // Tick history reads live_ticks. The market_ticks copy (a second write of
        // every tick through a queue) was removed on 2026-09-15: same rows, minus
        // the batches its writer dropped and without the vendor key, and the
        // verified Drive archive is now the long-term record.
        services.AddScoped<IMarketTickArchiveService, MarketTickArchiveService>();
        services.AddScoped<OptionChainService>();
        // The ATM straddle and IV history, read off the same chain; its caches are the shared IMemoryCache.
        services.AddScoped<StraddleService>();

        // The chain priced once a minute (option_chain_minutes): our own IV and
        // greeks on the parity forward, filled as captures land and backfilled
        // from the recorded days a little at a time outside market hours.
        services.AddScoped<Services.ChainMetrics.OptionChainMinuteWriter>();
        services.AddScoped<Services.ChainMetrics.ChainMetricsReader>();
        // The flow chart: the index candle by candle with the chain and the future beneath it.
        services.AddScoped<Services.ChainMetrics.OptionFlowReader>();
        // The volume profile page: the near future's one-minute bars over the last few sessions.
        services.AddScoped<Services.ChainMetrics.VolumeProfileReader>();
        services.AddSingleton<Services.ChainMetrics.OptionChainMetricsState>();
        services.AddHostedService<Services.ChainMetrics.OptionChainMetricsService>();

        // Alerts on those rows: the straddle band broken, an ATM IV jump, an
        // OI surge at a strike, the chain recorder stalling. Settings in
        // system_settings, shown and changed on the chain page's Alerts tab.
        services.AddScoped<Services.ChainMetrics.ChainAlertScanner>();
        services.AddSingleton<Services.ChainMetrics.ChainAlertState>();
        services.AddHostedService<Services.ChainMetrics.ChainAlertService>();

        // Raw ticks are a debugging aid, not the record — and nothing was ever
        // deleting them. A full disk stops ingestion, the API and every runner
        // at once, so the cheapest table gets a ceiling.
        services.AddSingleton(sp =>
        {
            var options = new TickRetentionOptions();
            sp.GetService<IConfiguration>()?.GetSection(TickRetentionOptions.SectionName).Bind(options);
            return options;
        });
        services.AddHostedService<TickRetentionService>();

        // The live runs' P&L minutes (28 Sep): a row per run per minute, for
        // good. The sweep is off unless RunPnlRetention:RetentionDays is set;
        // every datum is kept by default, and the nightly Drive archive copies
        // each closed day.
        services.AddSingleton(sp =>
        {
            var options = new RunPnlRetentionOptions();
            sp.GetService<IConfiguration>()?.GetSection(RunPnlRetentionOptions.SectionName).Bind(options);
            return options;
        });
        services.AddHostedService<RunPnlRetentionService>();

        services.AddScoped<IEquityGroupService, EquityGroupService>();

        services.AddScoped<ReferenceDataSeeder>();
        services.AddScoped<AdminBootstrapper>();

        services.AddScoped<IEquityLiveSnapshotService, EquityLiveSnapshotService>();

        services.AddScoped<AddEquityGroupToWatchlistUseCase>();

        // Redis Pub/Sub
        services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(sp => 
        {
            var connStr = configuration.GetConnectionString("Redis") ?? "localhost:6379";
            return StackExchange.Redis.ConnectionMultiplexer.Connect(connStr);
        });
        services.AddScoped<IRedisPublisherService, RedisPublisherService>();

        // One way for the platform to tell its operator something happened, on the
        // same path the strategy alerter already uses.
        services.AddScoped<ISystemNotifier, RedisSystemNotifier>();

        // Accounts, module grants and the grant check every guarded endpoint asks.
        services.AddScoped<ITokenValidityService, TokenValidityService>();
        services.AddScoped<IUserAdminService, UserAdminService>();
        services.AddScoped<IStrategyAccessService, StrategyAccessService>();

        // Candle-pattern alerts: the scanner reads live 1-minute bars, records
        // one alert per pattern per candle and sends Telegram through the same
        // Telegram:BotToken / Telegram:ChatId the alert subscriber uses.
        services.AddHttpClient(TelegramSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<TelegramSender>();
        services.AddSingleton<Patterns.PatternScannerState>();
        services.AddScoped<Patterns.PatternWatchPlanner>();
        services.AddScoped<Patterns.CandlePatternScanner>();
        services.AddHostedService<Patterns.CandlePatternAlertService>();

        // Indicator alerts (RSI, EMA cross, Supertrend, VWAP) beside them: the
        // same bars, candles, session gate, table and Telegram channel, with
        // their rules in config/indicator-alerts.txt.
        services.AddSingleton<Patterns.IndicatorScannerState>();
        services.AddSingleton<Patterns.IndicatorHistoryCache>();
        services.AddSingleton<Patterns.IndicatorAlertConfigSource>();
        services.AddScoped<Patterns.IndicatorAlertScanner>();
        services.AddHostedService<Patterns.IndicatorAlertService>();

        // Level alerts: each user's price and PCR levels, read every few seconds
        // from the quotes and chains already stored; an admin's also to Telegram.
        services.AddSingleton<LevelAlerts.LevelAlertState>();
        services.AddScoped<LevelAlerts.LevelAlertReader>();
        services.AddScoped<LevelAlerts.LevelAlertScanner>();
        services.AddHostedService<LevelAlerts.LevelAlertService>();

        return services;
    }
}
