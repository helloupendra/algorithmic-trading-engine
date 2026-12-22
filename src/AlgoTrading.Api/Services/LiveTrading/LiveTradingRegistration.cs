using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Providers.Upstox;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>Live trading through Upstox (docs/modules/upstox_connector.md, part 3), registered in one place.</summary>
public static class LiveTradingRegistration
{
    public const string SectionName = "LiveTrading";

    /// <summary>
    /// The router and its clock. Nothing reaches the broker unless a script is
    /// switched to Live on the console and Upstox orders are switched on
    /// (UPSTOX_ORDERS_ENABLED); a script in Shadow is worked and logged only.
    /// </summary>
    public static IServiceCollection AddLiveTrading(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<LiveTradingOptions>(configuration.GetSection(SectionName));

        services.AddSingleton<ILiveMarket>(sp => new DeskLiveMarket(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IMarketSessionService>()));
        services.AddSingleton<ILiveBrokerAccount>(sp => new UpstoxLiveAccount(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IOptionsMonitor<UpstoxSettings>>(),
            sp.GetRequiredService<UpstoxInstruments>(), TimeProvider.System));
        services.AddSingleton(sp => new ShadowVenue(sp.GetRequiredService<ILiveMarket>(), TimeProvider.System));
        services.AddSingleton(sp => new UpstoxVenue(sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System));
        services.AddSingleton<ILiveVenues, LiveVenues>();
        services.AddSingleton(sp => new LiveTradeLog(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IOptionsMonitor<LiveTradingOptions>>(),
            TimeProvider.System, sp.GetRequiredService<ILogger<LiveTradeLog>>()));
        services.AddSingleton(sp => new LiveOrderRouter(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILiveMarket>(), sp.GetRequiredService<ILiveBrokerAccount>(),
            sp.GetRequiredService<ILiveVenues>(), sp.GetRequiredService<LiveTradeLog>(), sp.GetRequiredService<IOptionsMonitor<LiveTradingOptions>>(),
            TimeProvider.System, sp.GetRequiredService<ILogger<LiveOrderRouter>>()));
        services.AddSingleton<ILiveOrderSink>(sp => sp.GetRequiredService<LiveOrderRouter>());
        services.AddSingleton<LiveTradingClock>();
        services.AddHostedService(sp => sp.GetRequiredService<LiveTradingClock>());
        services.AddScoped<LiveTradingDesk>();
        return services;
    }
}
