using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Infrastructure.Persistence;

/// <summary>
/// The primary Entity Framework Core database context for the application.
/// Manages connection to the PostgreSQL database and maps domain entities to tables.
/// </summary>
public class TradingDbContext : DbContext
{
    public TradingDbContext(DbContextOptions<TradingDbContext> options)
        : base(options)
    {
    }
    public DbSet<ManualOrderReceipt> ManualOrderReceipts => Set<ManualOrderReceipt>();
    public DbSet<Candle> Candles => Set<Candle>();

    /// <summary>The candles' first and last stamp and count per (symbol, resolution), kept by <c>CandleCoverageService</c>.</summary>
    public DbSet<CandleCoverage> CandleCoverage => Set<CandleCoverage>();

    public DbSet<BrokerSession> BrokerSessions => Set<BrokerSession>();
    public DbSet<BrokerConfig> BrokerConfigs => Set<BrokerConfig>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(TradingDbContext).Assembly);

        // Data lineage: every price row records which connector produced it. The
        // column is shaped once here rather than in each configuration, so a table
        // that gains the property later cannot end up with a different width.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            entityType.FindProperty(nameof(Candle.SourceKey))?.SetMaxLength(32);
        }
    }
    public DbSet<Instrument> Instruments => Set<Instrument>();
    public DbSet<SymbolSyncState> SymbolSyncStates => Set<SymbolSyncState>();
    public DbSet<LiveWatchlistItem> LiveWatchlistItems => Set<LiveWatchlistItem>();
    public DbSet<LiveQuoteLatest> LiveQuotesLatest => Set<LiveQuoteLatest>();
    public DbSet<LiveIngestorStatus> LiveIngestorStatuses => Set<LiveIngestorStatus>();
    public DbSet<LiveTick> LiveTicks => Set<LiveTick>();
    public DbSet<LiveBar> LiveBars => Set<LiveBar>();

    /// <summary>Per-strike option chain history — the only place open interest is recorded.</summary>
    public DbSet<OptionChainSnapshot> OptionChainSnapshots => Set<OptionChainSnapshot>();

    /// <summary>Each recorded minute of an expiry, priced: forward, our IV and greeks, totals. See <see cref="OptionChainMinute"/>.</summary>
    public DbSet<OptionChainMinute> OptionChainMinutes => Set<OptionChainMinute>();

    /// <summary>Past option bars by distance from the money, imported from Dhan's expired options endpoint.</summary>
    public DbSet<OptionHistoryBar> OptionHistoryBars => Set<OptionHistoryBar>();

    /// <summary>Minute bars with OI of listed option contracts, by the platform's symbol. See <see cref="OptionContractBar"/>.</summary>
    public DbSet<OptionContractBar> OptionContractBars => Set<OptionContractBar>();

    /// <summary>Dhan history requests answered with no bars, so a restart does not ask them again. See <see cref="DhanEmptyAnswer"/>.</summary>
    public DbSet<DhanEmptyAnswer> DhanEmptyAnswers => Set<DhanEmptyAnswer>();

    /// <summary>NSE's closing auction as Dhan streams it, every packet with its bytes. See <see cref="DhanCasPacket"/>.</summary>
    public DbSet<DhanCasPacket> DhanCasPackets => Set<DhanCasPacket>();

    /// <summary>One instrument's 200-level order book from Dhan, as snapshots and per-packet changes. See <see cref="DhanDepth200Update"/>.</summary>
    public DbSet<DhanDepth200Update> DhanDepth200Updates => Set<DhanDepth200Update>();

    /// <summary>One instrument's trade-bearing packets from Dhan's live feed, every one, unconflated. See <see cref="DhanTradePacket"/>.</summary>
    public DbSet<DhanTradePacket> DhanTradePackets => Set<DhanTradePacket>();

    /// <summary>US listings' minute bars from Dhan's Global Stocks Live Feed, recorded at night. See <see cref="DhanGlobalBar"/>.</summary>
    public DbSet<DhanGlobalBar> DhanGlobalBars => Set<DhanGlobalBar>();

    /// <summary>Each US listing's session: previous close, open, high, low, close. See <see cref="DhanGlobalSession"/>.</summary>
    public DbSet<DhanGlobalSession> DhanGlobalSessions => Set<DhanGlobalSession>();

    /// <summary>Dhan's news headlines with its own sentiment and stock codes. See <see cref="DhanNewsItem"/>.</summary>
    public DbSet<DhanNewsItem> DhanNewsItems => Set<DhanNewsItem>();

    /// <summary>Dhan's market movers, a snapshot every quarter hour of the session. See <see cref="DhanMarketMover"/>.</summary>
    public DbSet<DhanMarketMover> DhanMarketMovers => Set<DhanMarketMover>();

    /// <summary>Each trading day's cross-check of the desk's indicators against Dhan's. See <see cref="DhanTechnicalCheck"/>.</summary>
    public DbSet<DhanTechnicalCheck> DhanTechnicalChecks => Set<DhanTechnicalCheck>();

    /// <summary>Dhan's company fundamentals for the F&amp;O stocks, a snapshot a week. See <see cref="DhanCompanyInfoSnapshot"/>.</summary>
    public DbSet<DhanCompanyInfoSnapshot> DhanCompanyInfo => Set<DhanCompanyInfoSnapshot>();
    public DbSet<SimulationRun> SimulationRuns => Set<SimulationRun>();

    public DbSet<SimulationSignal> SimulationSignals => Set<SimulationSignal>();
    public DbSet<PaperOrder> PaperOrders => Set<PaperOrder>();
    public DbSet<PaperPosition> PaperPositions => Set<PaperPosition>();
    public DbSet<SimulationEquitySnapshot> SimulationEquitySnapshots => Set<SimulationEquitySnapshot>();

    /// <summary>Each live run's P&amp;L once a minute, for the Desk's day curve. See <see cref="RunPnlMinute"/>.</summary>
    public DbSet<RunPnlMinute> RunPnlMinutes => Set<RunPnlMinute>();
    public DbSet<StrategyDefinition> Strategies => Set<StrategyDefinition>();

    public DbSet<ExpiryRule> ExpiryRules => Set<ExpiryRule>();

    public DbSet<MarketTick> MarketTicks => Set<MarketTick>();

    public DbSet<EquityGroup> EquityGroups => Set<EquityGroup>();
    public DbSet<EquityGroupMember> EquityGroupMembers => Set<EquityGroupMember>();

    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<UserRefreshToken> UserRefreshTokens => Set<UserRefreshToken>();
    public DbSet<UserModuleGrant> UserModuleGrants => Set<UserModuleGrant>();
    public DbSet<StrategyPackage> StrategyPackages => Set<StrategyPackage>();
    public DbSet<StrategyPackageItem> StrategyPackageItems => Set<StrategyPackageItem>();
    public DbSet<UserStrategyGrant> UserStrategyGrants => Set<UserStrategyGrant>();
    public DbSet<UserWatchlistItem> UserWatchlistItems => Set<UserWatchlistItem>();
    public DbSet<UserInvite> UserInvites => Set<UserInvite>();
    public DbSet<ActivityLogEntry> ActivityLog => Set<ActivityLogEntry>();
    public DbSet<Whiteboard> Whiteboards => Set<Whiteboard>();
    public DbSet<ResearchNotebook> ResearchNotebooks => Set<ResearchNotebook>();

    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

    // The exchanges' own calendars: which days are closed, and which run special hours.
    public DbSet<MarketHoliday> MarketHolidays => Set<MarketHoliday>();
    public DbSet<MarketSpecialSession> MarketSpecialSessions => Set<MarketSpecialSession>();

    // Market factors: what the big participants hold and trade, futures build-up, and the event calendar.
    public DbSet<MarketParticipantOpenInterest> MarketParticipantOpenInterest => Set<MarketParticipantOpenInterest>();
    public DbSet<MarketCashFlow> MarketCashFlows => Set<MarketCashFlow>();
    public DbSet<MarketFuturesDaily> MarketFuturesDaily => Set<MarketFuturesDaily>();
    public DbSet<MarketEvent> MarketEvents => Set<MarketEvent>();

    // Market intelligence: what moves the Indian market, recorded with when the
    // desk first knew it (news, filings, global cues, breadth). See docs/modules/market_intelligence.md.
    public DbSet<NewsItem> NewsItems => Set<NewsItem>();
    public DbSet<CorporateAnnouncement> CorporateAnnouncements => Set<CorporateAnnouncement>();
    public DbSet<CorporateCalendarEvent> CorporateCalendar => Set<CorporateCalendarEvent>();
    public DbSet<MarketGlobalDaily> MarketGlobalDaily => Set<MarketGlobalDaily>();
    public DbSet<MarketQuoteSnapshot> MarketQuoteSnapshots => Set<MarketQuoteSnapshot>();
    public DbSet<MarketBreadthDaily> MarketBreadthDaily => Set<MarketBreadthDaily>();

    // Mutual funds: AMFI's scheme master, cleaned, and every scheme's daily NAV.
    // See docs/modules/mutual_funds_module.md.
    public DbSet<MutualFundScheme> MutualFundSchemes => Set<MutualFundScheme>();
    public DbSet<MutualFundNav> MutualFundNavs => Set<MutualFundNav>();

    // The fund report (Phase 2): NSE total-return indices, AMFI's TER, and each scheme's returns and peer ranks.
    public DbSet<MutualFundBenchmarkValue> MutualFundBenchmarkValues => Set<MutualFundBenchmarkValue>();
    public DbSet<MutualFundTer> MutualFundTers => Set<MutualFundTer>();
    public DbSet<MutualFundSchemeStats> MutualFundSchemeStats => Set<MutualFundSchemeStats>();
    public DbSet<MutualFundTypeStats> MutualFundTypeStats => Set<MutualFundTypeStats>();

    /// <summary>SEBI, NSE and BSE circulars that might bind the desk, for the Compliance Triage. See <see cref="RegulatoryCircular"/>.</summary>
    public DbSet<RegulatoryCircular> RegulatoryCirculars => Set<RegulatoryCircular>();

    /// <summary>The one alert sent for each circular that applies, and the owner's handled mark. See <see cref="ComplianceFollowUp"/>.</summary>
    public DbSet<ComplianceFollowUp> ComplianceFollowUps => Set<ComplianceFollowUp>();

    public DbSet<RiskEvent> RiskEvents => Set<RiskEvent>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();

    /// <summary>What Sentinel found wrong on the desk. Sentinel writes these rows directly; see <see cref="Incident"/>.</summary>
    public DbSet<Incident> Incidents => Set<Incident>();

    /// <summary>One row: when Sentinel last finished a round of checks. See <see cref="SentinelHeartbeat"/>.</summary>
    public DbSet<SentinelHeartbeat> SentinelHeartbeats => Set<SentinelHeartbeat>();

    /// <summary>Sentinel's scheduled and on-request desk checkups. Sentinel writes the reports; see <see cref="DeskCheckup"/>.</summary>
    public DbSet<DeskCheckup> DeskCheckups => Set<DeskCheckup>();

    /// <summary>Every question put to a hosted language model and its answer. See <see cref="AiCall"/>.</summary>
    public DbSet<AiCall> AiCalls => Set<AiCall>();

    /// <summary>What the AI agents wrote: run reviews, news extractions, incident explanations. See <see cref="AiReport"/>.</summary>
    public DbSet<AiReport> AiReports => Set<AiReport>();

    /// <summary>The docs' passages and their embeddings, for the Assistant's search. See <see cref="AiDocChunk"/>.</summary>
    public DbSet<AiDocChunk> AiDocChunks => Set<AiDocChunk>();

    /// <summary>What the agents read before they answer: the owner's notes and corrections, approved lessons. See <see cref="AiMemory"/>.</summary>
    public DbSet<AiMemory> AiMemories => Set<AiMemory>();

    /// <summary>Actions the Desk Assistant proposed, each run by code only after the owner's PIN. See <see cref="AiAction"/>.</summary>
    public DbSet<AiAction> AiActions => Set<AiAction>();

    /// <summary>The phones that may ask Ira by Apple Shortcut ("Hey Siri, Ira"): a hash of each token, never the token. See <see cref="AiPhoneToken"/>.</summary>
    public DbSet<AiPhoneToken> AiPhoneTokens => Set<AiPhoneToken>();

    /// <summary>The credentials Ira's server reads the data gateway (<c>api/data</c>) with: a hash of each, never the token. See <see cref="IraDataToken"/>.</summary>
    public DbSet<IraDataToken> IraDataTokens => Set<IraDataToken>();

    /// <summary>Which scripts trade at the broker, in shadow or live. See <see cref="LiveRoute"/>.</summary>
    public DbSet<LiveRoute> LiveRoutes => Set<LiveRoute>();

    /// <summary>The live trading log, never deleted. See <see cref="LiveTradeEvent"/>.</summary>
    public DbSet<LiveTradeEvent> LiveTradeEvents => Set<LiveTradeEvent>();

    /// <summary>The live ledger. See <see cref="LivePosition"/>.</summary>
    public DbSet<LivePosition> LivePositions => Set<LivePosition>();

    /// <summary>The Strategy Lab's saved strategies: the owner's words and the spec read from them. See <see cref="LabStrategy"/>.</summary>
    public DbSet<LabStrategy> LabStrategies => Set<LabStrategy>();

    /// <summary>The Strategy Lab's backtests, their progress and their reports. See <see cref="LabRun"/>.</summary>
    public DbSet<LabRun> LabRuns => Set<LabRun>();

    /// <summary>The Desk Assistant's exam: a frozen bank of questions about finished days, its sittings and their answers. See <see cref="AiExamQuestion"/>.</summary>
    public DbSet<AiExamQuestion> AiExamQuestions => Set<AiExamQuestion>();

    public DbSet<AiExam> AiExams => Set<AiExam>();

    public DbSet<AiExamAnswer> AiExamAnswers => Set<AiExamAnswer>();

    /// <summary>The decisions on record for the owner's Today page. See <see cref="OwnerDecision"/>.</summary>
    public DbSet<OwnerDecision> OwnerDecisions => Set<OwnerDecision>();

    /// <summary>Every look the AI Trader took: brief, plan, the rules' verdict, what was done. See <see cref="AiTraderDecision"/>.</summary>
    public DbSet<AiTraderDecision> AiTraderDecisions => Set<AiTraderDecision>();

    public DbSet<AiTraderShadowPosition> AiTraderShadowPositions => Set<AiTraderShadowPosition>();

    public DbSet<AiTraderBaseline> AiTraderBaselines => Set<AiTraderBaseline>();

    /// <summary>Past moments of each index with what followed: the AI Trader's base rates. See <see cref="AiTraderSituation"/>.</summary>
    public DbSet<AiTraderSituation> AiTraderSituations => Set<AiTraderSituation>();

    /// <summary>The Analysis module's forecasts: written before the open, scored after the close. See <see cref="Forecast"/>.</summary>
    public DbSet<Forecast> Forecasts => Set<Forecast>();

    /// <summary>The model versions allowed to issue forecasts, with their backtests.</summary>
    public DbSet<ForecastModel> ForecastModels => Set<ForecastModel>();

    /// <summary>What the candle-pattern scanner watches and whether it notifies.</summary>
    public DbSet<CandlePatternRule> CandlePatternRules => Set<CandlePatternRule>();

    /// <summary>Each user's price and PCR levels to be told about. See <see cref="LevelAlertRule"/>.</summary>
    public DbSet<LevelAlertRule> LevelAlertRules => Set<LevelAlertRule>();

    /// <summary>Every time a level alert fired. See <see cref="LevelAlertFire"/>.</summary>
    public DbSet<LevelAlertFire> LevelAlertFires => Set<LevelAlertFire>();

    // Multi-provider foundation: who we can connect to, who serves what, and
    // what each vendor calls an instrument we already know.
    public DbSet<BrokerAccount> BrokerAccounts => Set<BrokerAccount>();

    /// <summary>Each trader's account at the simulated broker.</summary>
    public DbSet<SimBrokerAccount> SimBrokerAccounts => Set<SimBrokerAccount>();

    /// <summary>A user's read-only links to their own broker accounts, for the Portfolio page. See <see cref="PortfolioConnection"/>.</summary>
    public DbSet<PortfolioConnection> PortfolioConnections => Set<PortfolioConnection>();

    /// <summary>What each linked account held when it was read. See <see cref="PortfolioSnapshot"/>.</summary>
    public DbSet<PortfolioSnapshot> PortfolioSnapshots => Set<PortfolioSnapshot>();
    public DbSet<ProviderBinding> ProviderBindings => Set<ProviderBinding>();
    public DbSet<InstrumentVendorSymbol> InstrumentVendorSymbols => Set<InstrumentVendorSymbol>();
    public DbSet<DataVendor> DataVendors => Set<DataVendor>();
}