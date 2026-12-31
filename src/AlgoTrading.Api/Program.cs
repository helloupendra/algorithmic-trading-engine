using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using System.Threading.RateLimiting;
using System.Net;
using System.IdentityModel.Tokens.Jwt;
/// <summary>
/// Application entry point. Configures services, routing, Swagger UI, and the DI container.
/// </summary>

using Microsoft.AspNetCore.Authorization;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Api.Security;
using AlgoTrading.Application.Configuration;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Prometheus;
using System.Text;
using AlgoTrading.Api.Hubs;



var builder = WebApplication.CreateBuilder(args);

// Local overrides for secrets (broker keys, DB password, JWT signing key).
// Generated from the repo-root .env by scripts/setup.sh|ps1 and git-ignored, so
// real credentials never reach a tracked file. Added last so it wins over both
// appsettings.json and appsettings.{Environment}.json.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Broker secrets, the trading PIN and FYERS tokens are stored encrypted with
// ASP.NET Data Protection. Its default "application discriminator" is the
// content-root PATH, so a payload written on one machine could not be read on
// another even with the same key ring — the first day on the server every
// stored credential decrypted to "The payload was invalid". A fixed name makes
// the payloads portable wherever the key ring travels (scripts/aws/migrate-db.sh
// copies ~/.aspnet/DataProtection-Keys with the database).
builder.Services.AddDataProtection().SetApplicationName("AlgoTrading");

// A risk-guard refusal is answered 409 and logged as a warning inside MVC, not
// as an unhandled exception (30 Sep: a daily-loss refusal became an "API error"
// incident). The handler below still answers 409 for anything outside MVC.
builder.Services.AddControllers(options => options.Filters.Add<AlgoTrading.Api.Services.RiskRefusalFilter>());

builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "AlgoTrading API", Version = "v1" });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Just paste your raw token here (no need to type 'Bearer ' first).",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });
});

// The live feed hub: who follows which prices, the coalescing dispatcher,
// desk events and the hub's logging (LiveFeedHubSetup), and the dispatcher's
// clock, which pushes each browser its prices every LiveFeed:PushIntervalMs.
builder.Services.AddLiveFeedHub(builder.Configuration);
builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveTickDispatcher>());
builder.Services.AddInfrastructure(builder.Configuration);

// Strategy runner plumbing: where Python lives, the catalog it reports, the
// registry of launched processes and the stop path.
builder.Services.AddSingleton<AlgoTrading.Api.Services.PythonEngineLocator>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.StrategyCatalogService>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.StrategyProcessRegistry>();
builder.Services.AddScoped<AlgoTrading.Api.Services.StrategyRunControl>();
builder.Services.AddScoped<AlgoTrading.Api.Services.KillSwitchControl>();
// A live start's checks and launch (the Start button and the AI Trader's starts), and a manual-book order (the ticket
// and the AI Trader's buys): one path each, whoever asks.
builder.Services.AddScoped(sp => new AlgoTrading.Api.Services.StrategyStartService(
    sp.GetRequiredService<AlgoTrading.Infrastructure.Persistence.TradingDbContext>(),
    sp.GetRequiredService<AlgoTrading.Api.Services.StrategyCatalogService>(),
    sp.GetRequiredService<AlgoTrading.Api.Services.StrategyProcessRegistry>(),
    sp.GetRequiredService<AlgoTrading.Api.Services.StrategyRunControl>(),
    sp.GetRequiredService<AlgoTrading.Api.Services.PythonEngineLocator>(),
    sp.GetRequiredService<AlgoTrading.Application.UseCases.LiveData.UpsertWatchlistItemUseCase>(),
    sp.GetRequiredService<AlgoTrading.Application.Interfaces.IStrategyAccessService>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AlgoTrading.Api.Configuration.StrategyRunnerOptions>>(),
    sp.GetRequiredService<ILogger<AlgoTrading.Api.Services.StrategyStartService>>()));
builder.Services.AddScoped(sp => new AlgoTrading.Api.Services.ManualOrderService(
    sp.GetRequiredService<AlgoTrading.Infrastructure.Persistence.TradingDbContext>(),
    sp.GetRequiredService<AlgoTrading.Application.Interfaces.IPaperTradingService>(),
    sp.GetRequiredService<AlgoTrading.Application.Interfaces.ILotSizeResolver>(),
    sp.GetRequiredService<ILogger<AlgoTrading.Api.Services.ManualOrderService>>(),
    sp.GetService<AlgoTrading.Application.Interfaces.IDeskEventPublisher>()));
// Whether a stored pid is still the runner it was: alive, gone, or cannot tell.
builder.Services.AddSingleton<AlgoTrading.Api.Services.IProcessProbe, AlgoTrading.Api.Services.SystemProcessProbe>();
// Read before every start: a runner is refused on a host short of memory.
builder.Services.AddSingleton<AlgoTrading.Api.Services.IHostMemory, AlgoTrading.Api.Services.ProcHostMemory>();
// Intraday vs carry forward (27 Sep): the per-position tick, the close's move of
// a run's ticked legs into the owner's manual book, and the manual book's own
// square-off of unticked positions at each exchange's close.
builder.Services.AddScoped<AlgoTrading.Api.Services.PositionCarryForward>();
builder.Services.AddScoped<AlgoTrading.Api.Services.ManualIntradaySquareOff>();
// The per-user history of live runs (list rows + per-user rollup).
builder.Services.AddScoped<AlgoTrading.Api.Services.LiveRunHistoryBuilder>();
builder.Services.AddScoped<AlgoTrading.Api.Services.RunCharges>();
// A live run's P&L as every screen states it (realized, marked open legs,
// charges, net), and the minute-by-minute record of it the Desk draws.
builder.Services.AddScoped<AlgoTrading.Api.Services.RunPnl>();
builder.Services.AddScoped<AlgoTrading.Api.Services.RunPnlRecorder>();
builder.Services.AddScoped<AlgoTrading.Api.Services.RunPnlSeriesBuilder>();
// The live data ingestor process: launch, durable pid, adoption after a restart.
builder.Services.AddSingleton<AlgoTrading.Api.Services.IngestorSupervisor>();
// One live feed per connector that declares live ticks, FYERS being the
// ingestor above. The registry builds the other vendors' supervisors itself,
// so a new vendor needs no registration here.
builder.Services.AddSingleton<AlgoTrading.Api.Services.FeedSupervisorRegistry>();
// What each connector is delivering right now, for its page in the Connectors module.
builder.Services.AddScoped<AlgoTrading.Api.Services.ProviderUsageService>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.ChainPollerSupervisor>();
builder.Services.AddScoped<AlgoTrading.Api.Services.OptionChainHealthService>();
// The automatic switch from a silent Dhan feed to FYERS: what it reads (the tick
// stream), what it drives (the supervisors above) and what it asks (FYERS's own
// profile, Dhan's). Dry run unless FeedFailover:DryRun is false.
builder.Services.Configure<AlgoTrading.Api.Configuration.FeedFailoverOptions>(
    builder.Configuration.GetSection(AlgoTrading.Api.Configuration.FeedFailoverOptions.SectionName));
builder.Services.AddSingleton<AlgoTrading.Api.Services.IFeedTickSource, AlgoTrading.Api.Services.RedisFeedTickSource>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.IFeedFailoverFeeds, AlgoTrading.Api.Services.SupervisedFeedFailoverFeeds>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.IFeedFailoverChecks, AlgoTrading.Api.Services.FeedFailoverChecks>();
// The backup price from Upstox for an open position while the feed is silent.
builder.Services.Configure<AlgoTrading.Api.Configuration.SparePriceOptions>(
    builder.Configuration.GetSection(AlgoTrading.Api.Configuration.SparePriceOptions.SectionName));
builder.Services.AddSingleton<AlgoTrading.Api.Services.SparePrices.ISparePriceSource, AlgoTrading.Api.Services.SparePrices.UpstoxSparePriceSource>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.SparePrices.ISparePriceSink, AlgoTrading.Api.Services.SparePrices.DeskSparePriceSink>();
// Which runner feed-stall reports reach Telegram: one per underlying per ten minutes.
builder.Services.AddSingleton<AlgoTrading.Api.Services.FeedStallAlertGate>();
// How many Python processes the Filter lab may have running at once.
builder.Services.AddSingleton<AlgoTrading.Api.Services.StrategyLabGate>();
// The signal alerter process, same shape. It was never registered, so every call
// to /api/Alerts/status, start and stop answered 500.
builder.Services.AddSingleton<AlgoTrading.Api.Services.AlertsSupervisor>();
builder.Services.AddHttpClient(nameof(AlgoTrading.Api.Services.InstrumentMasterService));
builder.Services.AddSingleton<AlgoTrading.Api.Services.InstrumentMasterService>();
// The price widgets' feed (docs/widget-api.md): one shared answer, cached for a second.
builder.Services.AddSingleton<AlgoTrading.Api.Services.Widget.WidgetQuotesService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.WatchlistPruneService>();
// The Telegram notifier, same shape. Started with the API rather than by hand:
// it used to be a sidecar, and the day nobody remembered to start it the
// platform ran all day without a single alert and looked perfectly healthy.
builder.Services.AddSingleton<AlgoTrading.Api.Services.NotifierSupervisor>();

// The market replay: its player (not a feed), the player's Redis status, and the monitor that ends a
// replay and squares its runs off (MarketReplayService).
builder.Services.AddSingleton<AlgoTrading.Api.Services.Replay.ReplaySupervisor>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Replay.IReplayPlayer, AlgoTrading.Api.Services.Replay.SupervisedReplayPlayer>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Replay.IReplayChannel, AlgoTrading.Api.Services.Replay.RedisReplayChannel>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Replay.IReplayRunStopper, AlgoTrading.Api.Services.Replay.ReplayRunStopper>();
// A vendor's recap feed (TrueData's evening replay), from the heartbeats: a desk replay never plays beside one.
builder.Services.AddScoped<AlgoTrading.Api.Services.Replay.IRecapFeeds, AlgoTrading.Api.Services.Replay.HeartbeatRecapFeeds>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Replay.MarketReplayService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Replay.IReplaySessions>(sp => sp.GetRequiredService<AlgoTrading.Api.Services.Replay.MarketReplayService>());
builder.Services.AddHostedService<AlgoTrading.Api.Services.Replay.ReplayMonitor>();
// The System page's server report: disk, memory, CPU, database size and growth.
// A singleton so its short cache and the previous CPU reading outlive a request.
builder.Services.AddSingleton<AlgoTrading.Api.Services.SystemHostService>();
builder.Services.AddHttpClient(nameof(AlgoTrading.Api.Services.SystemHostService));
builder.Services.AddSingleton<AlgoTrading.Api.Services.ServerIpService>();
builder.Services.AddHttpClient(nameof(AlgoTrading.Api.Services.ServerIpService));

// Backtesting: the backtest runner registry and its stop path, the coverage /
// backfill service and the view builders shared with the live runner.
builder.Services.AddSingleton<AlgoTrading.Api.Services.BacktestProcessRegistry>();
builder.Services.AddScoped<AlgoTrading.Api.Services.BacktestRunControl>();
builder.Services.AddScoped<AlgoTrading.Api.Services.BacktestDataService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.PositionGreeksBuilder>();
builder.Services.AddScoped<AlgoTrading.Api.Services.PositionViewBuilder>();
builder.Services.AddScoped<AlgoTrading.Api.Services.BacktestRunViewBuilder>();
// The Strategy Lab (docs/modules/strategy_lab.md): its runner registry and queue (one
// run at a time), the run control behind every status change, the lab_tool.py
// wrapper, the coverage reader and the read views.
builder.Services.AddSingleton<AlgoTrading.Api.Services.Lab.LabProcessRegistry>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Lab.ILabRunnerLauncher, AlgoTrading.Api.Services.Lab.LabRunnerLauncher>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Lab.IToolProcessRunner, AlgoTrading.Api.Services.Lab.ToolProcessRunner>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Lab.LabTool>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Lab.LabRunControl>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Lab.LabCoverage>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Lab.LabRunViews>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Lab.LabStrategies>();
// Research notebooks (docs/modules/research_notebook.md): one run at a time, its code in a locked box.
builder.Services.AddSingleton<AlgoTrading.Api.Services.Notebooks.INotebookHost, AlgoTrading.Api.Services.Notebooks.NotebookHostProcess>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Notebooks.NotebookRunner>();
// Every open leg across runs and manual books, for the Desk (GET /api/Positions/open).
builder.Services.AddScoped<AlgoTrading.Api.Services.OpenPositionsBuilder>();
// A day's orders and refusals across runs and manual books (GET /api/Orders).
builder.Services.AddScoped<AlgoTrading.Api.Services.OrdersBuilder>();

// The Desk Assistant's read-only desk tools (AiToolbox picks them up by name).
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.RunsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.RunTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.OpenPositionsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.QuotesTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.OptionChainTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.NewsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.IncidentsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.CheckupTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ForecastsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.StrategySpecTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.SearchDocsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.StrategyHistoryTool>();
// The other agents' chat tools: what each reads of its own work when the owner talks with it (AiAgentDef.ChatTools).
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderDecisionsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderDecisionTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderBookTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderScoreboardTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderLessonsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderLookNowTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.TradeReviewsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.TradeReviewTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.NewsEventsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.NewsEventTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.IncidentTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.IncidentExplanationsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AnalystReportsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AnalystReportTool>();
// The Validator's, the Risk Memo's and the Execution Reporter's records, for their chats.
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.AiTraderChecksTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.DataChecksTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.CircularsTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ResearchNotesTool>();
// Ira's actions (Ai:Actions): the Desk Assistant's five proposal tools, offered only in an admin's chat. A proposal is a
// pending ai_actions row; code carries it out only after the owner's PIN, through the services the console's buttons use.
// An account close stops its runs four at a time, each in its own scope (IraAccountCloser).
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiActions.IraPinGuard>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiActions.IIraActionHands, AlgoTrading.Api.Services.AiActions.IraDeskHands>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiActions.IraActionResolver>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiActions.IraActions>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ProposeStopRunTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ProposeStartRunTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ProposeSquareOffTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ProposeAgentSwitchTool>();
builder.Services.AddScoped<AlgoTrading.Infrastructure.Ai.IAiTool, AlgoTrading.Api.Services.AiTools.ProposeCloseAccountTool>();
// The desk's own embedding model on this server's CPU (tools/embed_texts.py), started on the first text it is given and
// put away when it is not used. The re-embedding moves search and memory to it (AI → POST embeddings/reembed).
builder.Services.AddSingleton<AlgoTrading.Infrastructure.Ai.ILocalEmbeddingHost, AlgoTrading.Api.Services.AiSearch.LocalEmbeddingProcess>();
builder.Services.AddSingleton<AlgoTrading.Infrastructure.Ai.LocalEmbeddingClient>();
// Keeps the docs' search index in step with docs/ (only passages that changed are embedded again).
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiSearch.AiDocIndexer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlgoTrading.Api.Services.AiSearch.AiDocIndexer>());
// The Desk Assistant on the desk's Telegram bot, for linked owners only; long polls with its own client (50 s).
builder.Services.AddHttpClient(AlgoTrading.Api.Services.AiTelegram.TelegramAssistant.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(75));
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiTelegram.TelegramPairing>();
// The assistant's one voice ("Ira", Ai:Voice): questions written down on Bedrock, answers spoken back by Amazon Polly,
// its name and its Polly back-off shared by Telegram's voice notes and the console's AI → Assistant (api/Ai/voice/*).
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiVoice.AiVoiceService>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiTelegram.TelegramVoice>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiTelegram.TelegramAssistant>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlgoTrading.Api.Services.AiTelegram.TelegramAssistant>());
// Ira speaks first (Ai:Voice:Alerts): the AI Trader acting live, risk stops, high and critical incidents, and the 09:10
// and 15:40 IST briefings, to the linked owners' private chats as text and a voice note; one pass a minute.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiVoice.IIraDesk, AlgoTrading.Api.Services.AiVoice.IraDesk>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.AiVoice.IraAlertService>();
// Ira on the phone (Ai:Phone): "Hey Siri, Ira" asks POST api/Ira/ask with a phone token made on the console (only its
// SHA-256 is stored), through the same gateway as a console question, source phone; a phone's last turns for half an hour.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiPhone.IraPhoneTokens>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiPhone.IraPhoneConversations>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiPhone.IraPhoneAsk>();
// The read-only data gateway (GET api/data/…, docs/modules/ira_data_gateway.md): Ira's server asks the desk's news,
// movers, company info, indicators, chains, prices and paper runs with a data token an admin made (only its SHA-256 is
// stored), rate-limited per token, every query in a READ ONLY transaction with a statement timeout.
AlgoTrading.Api.Services.DataGateway.DataGatewayRegistration.AddDataGateway(builder.Services, builder.Configuration);
// Live trading through Upstox (Trade → Live): every paper fill of a script the owner switched to Shadow or Live is worked
// by the owner's rules (limit at the touch, 10 s, three tries, 15:10 square-off) and logged line by line; Shadow sends
// nothing, Live sends only with UPSTOX_ORDERS_ENABLED. docs/modules/upstox_connector.md, part 3.
AlgoTrading.Api.Services.LiveTrading.LiveTradingRegistration.AddLiveTrading(builder.Services, builder.Configuration);
// The agents' memory: the owner's notes, verdicts and corrections, and the check's lessons (AI → Memory).
builder.Services.AddScoped<AlgoTrading.Api.Services.AgentMemory.AiMemoryService>();
// The owner's one page (Today): trading, agents, learning, system and decisions at a glance.
builder.Services.AddScoped<AlgoTrading.Api.Services.Today.TodayBuilder>();
// New lessons reach the owner on Telegram with Approve and Reject.
builder.Services.AddSingleton<AlgoTrading.Api.Services.AgentMemory.IAiLessonNotifier>(sp => sp.GetRequiredService<AlgoTrading.Api.Services.AiTelegram.TelegramAssistant>());

// The scheduled AI agents (Phase 3): advisory reports, each behind its switch on the AI page.
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiAgents.AiSchedulerState>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.AiReportWriter>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.TradeReviewerAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.IncidentExplainerAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.NewsAnalystAgent>();
// The big news, rated every two minutes around the clock; Ira tells the owner (16 Nov 2026).
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.MarketImpactAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.AssistantCheckAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.AssistantExamAgent>();
// The Phase 4 agents that word what code measured: the data checks (night and 08:00), the week's circulars
// (Saturdays), the week's backtests and paper results (Sundays). None runs from 09:00 to 15:45 on a trading day.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.DataCuratorChecks>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.DataCuratorAgent>();
// A circular that applies is told once, directly: the Desk System channel, and Ira from its follow-up row.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.ComplianceAlerts>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.ComplianceTriageAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IPaperResults, AlgoTrading.Api.Services.AiAgents.LivePaperResults>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.StrategyResearchData>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.StrategyResearcherAgent>();
// The AI Trader: the brief, its account's facts, and the agent (shadow until Ai:AiTraderExecute).
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.IAiTraderBriefs, AlgoTrading.Api.Services.AiTrader.MarketBriefBuilder>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.IAiTraderBooks, AlgoTrading.Api.Services.AiTrader.AiTraderBookReader>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.IAiTraderQuotes, AlgoTrading.Api.Services.AiTrader.AiTraderQuotes>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderShadowBook>();
// The shadow book's minute check, every minute whether the AI Trader is on or off.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderShadowCheck>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.AiTrader.AiTraderShadowWatcher>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.IBaselineMarket, AlgoTrading.Api.Services.AiTrader.BaselineMarket>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderBaselineScorer>();
// Its base rates: past moments of each index and what followed (ai_trader_situations), built outside the session and
// read from memory by the brief's "similar past moments" section.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.SituationCalendar>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderSituationBuilder>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.SimilarMomentsSection>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiTrader.AiTraderSituationLibrary>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiTrader.AiTraderSituationsStatus>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.AiTrader.AiTraderSituationsService>();
// Its paper execution (10 Oct): its own manual book and strategy runs, the Validator and the Risk Memo before a buy or
// start, and the Execution Reporter on each of its fills (after the AI Trader, so a look's fill is noted in its tick).
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.IAiTraderRuns, AlgoTrading.Api.Services.AiTrader.AiTraderRuns>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderValidator>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderRiskMemo>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderExecution>();
// A rehearsal of the Validator and the Risk Memo on past plans, placing and recording nothing (POST api/AiTrader/checks/dry-run).
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderChecksDryRun>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiTrader.AiTraderAgent>();
// The desk analysts (Phase 4): facts computed by code, every number in the answer checked against them. After the AI
// Trader, so its look never waits on an analyst's call in the same minute (it reads their reports already written).
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.MacroAnalystAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.TechnicalAnalystAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.OptionsAnalystAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.FundamentalAnalystAgent>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiTrader.AiTraderExecutionReporter>();
// The AI's one Telegram digest a day (the AI Trader's day and the run reviews); last, so a tick's other work is in it.
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiAgents.AiDailyDigest>();
// The AI Trader's lessons: a reflection on each finished day, each lesson tested on past looks; after the digest, so nothing waits behind it.
builder.Services.AddSingleton<AlgoTrading.Api.Services.AiTrader.AiTraderLessonState>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.IRecordedMarket, AlgoTrading.Api.Services.AiTrader.RecordedMarket>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderReflection>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiTrader.AiTraderLessonCheck>();
builder.Services.AddScoped<AlgoTrading.Api.Services.AiAgents.IAiScheduledAgent, AlgoTrading.Api.Services.AiTrader.AiTraderLessonAgent>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.AiAgents.AiAgentScheduler>();
// The morning plan against what is live (GET /api/Desk/plan); Desk:PlanFile overrides where it is read from.
builder.Services.Configure<AlgoTrading.Api.Configuration.DeskOptions>(
    builder.Configuration.GetSection(AlgoTrading.Api.Configuration.DeskOptions.SectionName));
builder.Services.AddScoped<AlgoTrading.Api.Services.DeskPlanBuilder>();
// Settles the manual book's expired contracts (CarriedPositionsService runs it).
builder.Services.AddScoped<AlgoTrading.Api.Services.ExpirySettler>();

// Hosted services start sequentially in registration order, and an
// IHostedService's StartAsync runs to completion before the next one starts.
// The reconcilers therefore come FIRST: runs left Running by a previous API
// process are adopted (by stored pid) or closed before the risk guard and the
// market-close service take their first look at the registry. Registered the
// other way round, a restart after 15:30 IST would let MarketHoursService
// sweep an empty registry, mark today's shutdown done and leave the runners
// adopted a moment later trading all evening. (Since 27 Sep its run sweep asks
// every minute, so that would now cost a minute, not an evening.)
builder.Services.AddHostedService<AlgoTrading.Api.Services.BacktestStartupReconciler>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.LiveRunStartupReconciler>();
// Lab runs a previous API process left open: Failed when their runner is gone.
builder.Services.AddHostedService<AlgoTrading.Api.Services.Lab.LabStartupReconciler>();
// Feeds and the chain poller left running by the previous API: adopted now, so
// their own log files are read into api.log from the start (28 Sep).
builder.Services.AddHostedService<AlgoTrading.Api.Services.DaemonOutputAdoption>();
// Register the background service that guards active runs against global kill-switches and rate limits
builder.Services.AddHostedService<AlgoTrading.Api.Services.StrategyRiskGuardService>();
// Squares off each run at its market's close (NSE/BSE 15:30, 15:45 from 7 Dec 2026; MCX at the MCX close) and stops the feeds
builder.Services.AddHostedService<AlgoTrading.Api.Services.MarketHoursService>();
// Once a minute: each live run's P&L (and a last row for a run that just ended).
builder.Services.AddHostedService<AlgoTrading.Api.Services.RunPnlRecorderService>();
// During the NSE session: a Dhan feed silent past its own reconnect is switched to FYERS (once a day), or in a dry run reported.
builder.Services.AddHostedService<AlgoTrading.Api.Services.FeedFailoverService>();
// Every 2 s with a position open: a feed silent for 30 s has its index and contract priced from Upstox, for exits only.
builder.Services.AddHostedService<AlgoTrading.Api.Services.SparePrices.SparePriceService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.NightlyArchiveService>();
// The stored-history inventory (GET api/MarketData/coverage): new candles recounted every
// minute, every (symbol, resolution) recounted each night at quiet hours (data_module.md).
builder.Services.AddHostedService<AlgoTrading.Api.Services.CandleCoverageService>();
// Hand-placed positions held overnight: kept on the feed, settled at expiry
// (after the close, and on start-up for anything that expired while down).
builder.Services.AddHostedService<AlgoTrading.Api.Services.CarriedPositionsService>();
// NSE's evening market-factor files (participant OI, F&O bhavcopy, FII/DII), fetched after 18:00 IST.
builder.Services.AddHostedService<AlgoTrading.Api.Services.MarketFactorsSyncService>();
// Mutual funds (docs/modules/mutual_funds_module.md): AMFI's daily NAV file at 23:30 IST
// (07:00 retry), and the NAV history backfill, which runs only once an admin asks for it.
builder.Services.AddHostedService<AlgoTrading.Api.Services.MutualFundNavSyncService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.MutualFundBackfillService>();
// The fund report's nightly jobs after the NAV sync (23:45 IST): NSE total-return indices, AMFI's TER and the
// category ranking; never in market hours. The report's written summary goes through the AI gateway (Bedrock only).
builder.Services.AddHostedService<AlgoTrading.Api.Services.MutualFundAnalyticsService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.MutualFunds.IMutualFundSummaryModel, AlgoTrading.Api.Services.MutualFunds.GatewayMutualFundSummaryModel>();
builder.Services.AddScoped<AlgoTrading.Api.Services.MutualFunds.MutualFundSummaryWriter>();
// The Analysis module's forecasts: `python -m analysis issue` at 08:50 IST and
// `score` at 15:50 IST on NSE trading days, plus a catch-up score after start-up.
builder.Services.AddSingleton<AlgoTrading.Api.Services.ForecastJobRunner>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.ForecastScheduler>();
// NSE's closing auction from Dhan's CAS feed: `python -m market_data.live.dhan_cas`
// from 15:28 to 15:42 IST on trading days from 7 Dec 2026, off unless Dhan:Cas:Enabled.
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanCasScheduler>();
// Dhan's 200-level depth of the NIFTY near-month future: `python -m market_data.live.dhan_depth`
// from the open to the derivatives close on trading days, off unless Dhan:Depth200:Enabled.
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanDepth200Scheduler>();
// Every trade-bearing packet of the same future, unconflated, for the footprint:
// `python -m market_data.live.dhan_trades` from 15 minutes before the open to the
// derivatives close on trading days, off unless Dhan:Trades:Enabled.
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanTradesScheduler>();
// Dhan's Global Stocks Live Feed at night: `python -m market_data.live.dhan_global` for each
// US session, five minutes before the New York open to ten after the close, off unless
// Dhan:Global:Enabled. The reader gives the morning job and Ira the night's line.
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanGlobalScheduler>();
builder.Services.AddScoped<AlgoTrading.Api.Services.DhanGlobalOvernightReader>();
// Dhan's news headlines and market movers (₹999 plan), REST through the rate gate,
// each off unless Dhan:News:Enabled / Dhan:Movers:Enabled; their Ira sections too.
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanNewsService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanMoversService>();
// The daily cross-check of the desk's indicators against Dhan's Technical Data (16:30 IST)
// and the weekly Company Info snapshot of the F&O stocks (Saturday 08:00 IST), each off
// unless Dhan:Technical:Enabled / Dhan:CompanyInfo:Enabled.
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanTechnicalCrossCheckService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.DhanCompanyInfoService>();
// Market intelligence: what moves the market, each row stamped with when the
// desk first knew it (docs/modules/market_intelligence.md). Every recorder has
// its own MarketIntelligence:*Enabled switch; none opens a broker or feed.
builder.Services.AddHostedService<AlgoTrading.Api.Services.NewsRecorderService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.CorporateFilingsRecorderService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.QuoteSnapshotRecorderService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.GlobalDailyRecorderService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.MarketIntelligenceBackfillService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.NewsScoringScheduler>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.RegulatoryCircularsRecorderService>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.MarketPulseSubscriptionService>();
// Alert Subscriber Service for logic engine pub/sub
builder.Services.AddHostedService<AlgoTrading.Api.Services.AlertSubscriberService>();
// Keeps the Telegram notifier running for as long as the API does.
builder.Services.AddHostedService<AlgoTrading.Api.Services.NotifierStartupService>();

builder.Services.AddHostedService<AlgoTrading.Api.Hubs.LiveSessionMonitor>();

// The Portfolio page (docs/modules/portfolio.md): a user's own broker accounts, read only, and a factual report on
// them. The broker clients are registered by the infrastructure (PortfolioRegistration); the link states and the sync
// gate live in memory, one per process; old snapshots are deleted after 90 days.
builder.Services.AddSingleton<AlgoTrading.Api.Services.BrokerOAuthStates>();
builder.Services.AddSingleton<AlgoTrading.Api.Security.SignInThrottle>();
builder.Services.AddScoped<AlgoTrading.Api.Services.BrokerOAuthFlow>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Portfolio.PortfolioLinkStates>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Portfolio.PortfolioSyncGate>();
builder.Services.AddSingleton<AlgoTrading.Api.Services.Portfolio.PortfolioSessions>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Portfolio.PortfolioPrices>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Portfolio.PortfolioLinkService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Portfolio.PortfolioReportService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Portfolio.PortfolioSyncService>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Portfolio.IPortfolioSummaryModel, AlgoTrading.Api.Services.Portfolio.GatewayPortfolioSummaryModel>();
builder.Services.AddScoped<AlgoTrading.Api.Services.Portfolio.PortfolioSummaryWriter>();
builder.Services.AddHostedService<AlgoTrading.Api.Services.Portfolio.PortfolioRetentionService>();


builder.Services.Configure<JwtOptions>(
    builder.Configuration.GetSection("Jwt"));

builder.Services.Configure<AlgoTrading.Api.Configuration.StrategyRunnerOptions>(
    builder.Configuration.GetSection(AlgoTrading.Api.Configuration.StrategyRunnerOptions.SectionName));

builder.Services.AddScoped<PasswordHasher<AppUser>>();
builder.Services.AddScoped<IAuthService, AuthService>();

var jwtOptions = builder.Configuration.GetSection("Jwt").Get<JwtOptions>()
                ?? throw new InvalidOperationException("Jwt configuration is missing.");

// The repository is public, and so are the placeholder keys in appsettings.json and .env.example: a server left on
// one of them signs tokens anyone can forge. Refused outside Development, as is a key too short for HMAC-SHA256.
AlgoTrading.Api.Security.JwtKeyGuard.EnsureUsable(jwtOptions.SecretKey, builder.Environment.IsDevelopment());

var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SecretKey));

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,

            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,

            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,

            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };

        // A valid signature and an unexpired lifetime are not enough. Disabling an
        // account, resetting its password or signing it out sets a cutoff, and any
        // token issued before it is refused here — otherwise the token already in
        // someone's hands would keep working for up to its full hour.
        options.Events = new JwtBearerEvents
        {
            // A browser cannot put a header on a WebSocket or EventSource, so
            // SignalR sends the bearer token as ?access_token= on the hub
            // path. Without this the upgrade answered 401, every client fell
            // back to long polling, and the live feed was "fast" on paper only.
            // Limited to the hub path: a token in a query string is never
            // accepted for an ordinary API call.
            OnMessageReceived = context =>
            {
                // Metrics use their own scrape credential; never try to parse
                // it as a console JWT or let a console session open metrics.
                if (context.Request.Path.StartsWithSegments(MetricsAuthentication.Path, StringComparison.OrdinalIgnoreCase))
                {
                    context.NoResult();
                    return Task.CompletedTask;
                }

                // A phone token (Bearer ira_…) is not a JWT and opens only POST api/Ira/ask, through its own scheme, as
                // a data token (Bearer irad_…) opens only the data gateway's GETs: left alone here, neither is a
                // credential on any other endpoint, and neither is ever validated or logged as a JWT.
                if (IraPhoneAuthentication.CarriesPhoneToken(context.Request) || IraDataAuthentication.CarriesDataToken(context.Request))
                {
                    context.NoResult();
                    return Task.CompletedTask;
                }

                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            },
            OnTokenValidated = SessionAuthentication.ValidateAsync,

        };
    })
    // The phone token's scheme, consulted only by the IraPhone policy on POST api/Ira/ask.
    .AddIraPhoneTokens()
    // The data token's scheme, consulted only by the IraData policy on the data gateway (GET api/data/…).
    .AddIraDataTokens()
    .AddMetricsScraping(builder.Configuration);

// Deny by default. Any endpoint without explicit authorization metadata requires a
// valid token, so a newly added controller is protected the moment it is written
// rather than the moment someone remembers to add [Authorize]. Public endpoints
// (login, register, broker OAuth callback) opt out with [AllowAnonymous].
// Behind the Cloudflare tunnel every request arrives from localhost; the real
// client is in X-Forwarded-For, which cloudflared sets. Without this a per-IP
// limit below would count the whole internet as one caller, and the audit log
// would record 127.0.0.1 for everyone. Only loopback is trusted to set it.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});

// Sign-in is the one anonymous endpoint that accepts a password, and on a
// public domain it will be guessed at. Ten attempts a minute per address is
// generous for a person and useless for a script; the same window covers
// refresh so a stolen refresh token cannot be replayed in bulk.
//
// The machines on this host are counted separately, and generously. Every
// strategy runner signs in as it boots, and on 2026-09-24 the morning job
// started twenty-six of them: the eleventh onwards were refused, exited, and
// fifteen runs never traded. A program on the loopback interface has already
// passed the machine's own door — the password still has to be right — so it
// gets a limit sized for the desk rather than for a stranger guessing.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // So a refused caller knows to wait rather than to give up. The window is a
    // minute; the segments make the real wait shorter, and honest either way.
    options.OnRejected = (context, cancellationToken) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "20";
        return ValueTask.CompletedTask;
    };

    options.AddPolicy(RateLimitPolicies.SignIn, context =>
    {
        var address = context.Connection.RemoteIpAddress;
        bool local = address is not null && IPAddress.IsLoopback(address);

        return RateLimitPartition.GetSlidingWindowLimiter(
            local ? "loopback" : address?.ToString() ?? "unknown",
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = local ? 120 : 10,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0,
            });
    });
});

builder.Services.AddAuthorizationBuilder().AddPlatformPolicies();

// The browser client sends its bearer token from a different origin, so the allowed
// origins are explicit and configurable. AllowAnyOrigin is never used: combined with
// credentialed requests it would let any site on the internet drive this API.
var corsOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? new[] { "http://localhost:5173", "http://localhost:3000" };

builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicies.WebClient, policy =>
    {
        policy.WithOrigins(corsOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

var app = builder.Build();

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exceptionHandlerPathFeature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
        if (exceptionHandlerPathFeature?.Error is AlgoTrading.Application.Exceptions.RiskViolationException riskEx)
        {
            context.Response.StatusCode = AlgoTrading.Api.Services.UnhandledExceptionStatus.For(riskEx);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = riskEx.Message });
        }
        else if (exceptionHandlerPathFeature?.Error != null)
        {
            context.Response.StatusCode = AlgoTrading.Api.Services.UnhandledExceptionStatus.For(exceptionHandlerPathFeature.Error);
            context.Response.ContentType = "application/json";
            if (app.Environment.IsDevelopment())
            {
                await context.Response.WriteAsJsonAsync(new 
                { 
                    error = exceptionHandlerPathFeature.Error.Message,
                    stackTrace = exceptionHandlerPathFeature.Error.StackTrace 
                });
            }
            else
            {
                await context.Response.WriteAsJsonAsync(new { error = "An unexpected error occurred." });
            }
        }
    });
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();

    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "AlgoTrading.Api v1");
    });
}

// Serves the built web client from wwwroot so the API and frontend share one
// origin (and one tunnel URL). Populated by `npm run build` — see scripts/go-live.sh.
// Forwarded headers come first so the HTTPS check below sees the scheme the
// tunnel forwarded, not the plain HTTP hop between cloudflared and Kestrel.
app.UseForwardedHeaders();

// Security headers on every response. The content-security policy is strict on
// the console and the API, and lets the public pages load Cloudflare Web
// Analytics' beacon: see SecurityHeaders for both and why.
app.Use(async (context, next) =>
{
    var h = context.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    // The microphone for the console's own pages only: AI → Assistant records a spoken question (the browser still
    // asks the viewer first).
    h["Permissions-Policy"] = "camera=(), microphone=(self), geolocation=(), payment=(), usb=()";
    h["Cross-Origin-Opener-Policy"] = "same-origin";
    // Strict everywhere; the public pages also allow Cloudflare Web Analytics (see SecurityHeaders).
    h["Content-Security-Policy"] = AlgoTrading.Api.Services.SecurityHeaders.ContentSecurityPolicy(context.Request.Path.Value);
    if (context.Request.IsHttps)
    {
        // A year, subdomains included: the console is only ever served over
        // Cloudflare's TLS, so a browser may refuse plain HTTP outright.
        h["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    }
    await next();
});

// Signed-in console paths: never indexed (X-Robots-Tag below).
string[] ConsolePrefixes = ["/admin", "/trader", "/desk", "/markets", "/trade", "/research", "/data", "/system", "/account",
    "/notebook", "/login", "/invite", "/api", "/hubs", "/ira", "/portfolio", "/funds", "/ai", "/today", "/forbidden", "/r/"];
// A folder page asked without its trailing slash (/docs, /docs/architecture, /report2/spark) → its folder form.
AlgoTrading.Api.Services.ConsoleSite.UseFolderRedirects(app);
app.Use(async (context, next) =>
{
    var p = context.Request.Path.Value ?? string.Empty;
    // The console is behind a sign-in and is not a page to index; the landing
    // page and the docs are the public face. The workspaces' paths are the
    // console's pages (web/src/lib/routeMap.ts); /admin and /trader stay listed
    // for the old links that redirect from them.
    if (ConsolePrefixes.Any(prefix => p.StartsWith(prefix, StringComparison.Ordinal)))
    {
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }
    await next();
});

// "/" is the static homepage (home.html) when the build has one; see ConsoleSite.UseConsoleDefaultFiles.
AlgoTrading.Api.Services.ConsoleSite.UseConsoleDefaultFiles(app);
AlgoTrading.Api.Services.ConsoleSite.UseConsoleStaticFiles(app);

app.UseRouting();
app.UseHttpMetrics();

app.UseCors(CorsPolicies.WebClient);

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// After authentication, so every entry knows who made the request; before the
// endpoints, so it sees the status they return. Reads are skipped and bodies are
// never stored — see ActivityLogMiddleware.
app.UseMiddleware<AlgoTrading.Api.Services.ActivityLogMiddleware>();

// A view-only account changes nothing: every write it sends is refused here, but for its own session's, as is a
// read that changes something anyway. After the activity log, so a refused attempt is still on the record.
app.UseViewOnlyGuard();

app.MapControllers();

// Only the dedicated scraper credential opens metrics, even through the public
// tunnel or from localhost. It grants no access to the rest of the API.
app.MapScrapeEndpoint();

// Whether Dhan and FYERS are signed in, read at scrape time for the Grafana board (docs/modules/monitoring.md).
AlgoTrading.Api.Services.BrokerSessionMetrics.Register(app.Services);

// SPA fallback: any non-API route serves the React app's index.html so
// client-side routing works on hard refresh / deep links; /ira serves the
// phone app's shell (ira.html). API and hub paths are excluded on purpose: an
// unknown /api route must answer 404, never a cacheable HTML document that a
// client then mistakes for JSON. The documentation site under /docs is static
// HTML of its own; the SPA fallback must not swallow it. A docs address
// without its trailing slash (/docs, /docs/architecture) is sent to the
// canonical one so every page has exactly one URL for search engines and for
// people. See ConsoleSite.
AlgoTrading.Api.Services.ConsoleSite.MapConsoleFallbacks(app);

// Signed-in callers only, and closed when the token it opened with expires;
// see LiveFeedHubSetup for why each.
app.MapLiveFeedHub();



using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;

    var dbContext = services.GetRequiredService<TradingDbContext>();
    // Migrations get a long command timeout: a rebuild of a large table's key
    // (live_ticks at 7.6M rows took 33 s for the key alone) is killed at the
    // default 30 s and rolled back. This context is used for the migration
    // only; request-scoped contexts keep the default.
    dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
    // /health does not answer until this is over, so the desk is told a migration
    // is running and leaves this process alone. A throw skips Done() on purpose:
    // see StartupMigrationMarker.
    var pendingMigrations = (await dbContext.Database.GetPendingMigrationsAsync()).ToList();
    var migrationMarker = pendingMigrations.Count == 0 ? null : AlgoTrading.Api.Services.StartupMigrationMarker.Begin(
        Environment.GetEnvironmentVariable(AlgoTrading.Api.Services.StartupMigrationMarker.PathVariable),
        pendingMigrations, app.Logger, DateTimeOffset.UtcNow);
    await dbContext.Database.MigrateAsync();
    migrationMarker?.Done();

    var seeder = services.GetRequiredService<ReferenceDataSeeder>();
    await seeder.SeedAsync();

    // After seeding, before anything asks whether the market is open. A load
    // failure is logged and left visible (every session answer then carries a
    // calendar warning) rather than stopping the API.
    try
    {
        await services.GetRequiredService<IMarketCalendar>().RefreshAsync();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Market calendar could not be loaded; session checks will know weekends only.");
    }

    // Runs after seeding so it can promote a seeded account if one matches.
    var adminBootstrapper = services.GetRequiredService<AdminBootstrapper>();
    await adminBootstrapper.EnsureAdminAsync();
    await adminBootstrapper.EnsureServiceAccountAsync();
}


app.Run();
