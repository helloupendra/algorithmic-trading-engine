namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>The data gateway's services, registered in one place for the API and the tests' hosts alike.</summary>
public static class DataGatewayRegistration
{
    /// <summary>
    /// The options (<c>DataGateway</c>), the tokens, the limiter, the call filter and one query service per endpoint.
    /// The authentication scheme is added with the others (<c>AddIraDataTokens</c>) and the policy with the platform's.
    /// </summary>
    public static IServiceCollection AddDataGateway(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DataGatewayOptions>(configuration.GetSection(DataGatewayOptions.SectionName));
        services.AddScoped<IraDataTokens>();
        services.AddSingleton<DataGatewayLimiter>();
        services.AddScoped<DataGatewayCallFilter>();
        services.AddScoped<DataGatewaySymbols>();
        services.AddScoped<GatewayCatalog>();
        services.AddScoped<GatewayNews>();
        services.AddScoped<GatewayMovers>();
        services.AddScoped<GatewayCompanyInfo>();
        services.AddScoped<GatewayTechnical>();
        services.AddScoped<GatewayOptionChain>();
        services.AddScoped<GatewayPriceHistory>();
        services.AddScoped<GatewayRuns>();
        services.AddScoped<GatewayServer>();
        services.AddScoped<GatewayDesk>();
        services.AddScoped<GatewayLiveRuns>();
        services.AddScoped<GatewayPositions>();
        services.AddScoped<GatewayIncidents>();
        services.AddScoped<GatewayRisk>();
        services.AddSingleton(sp => new DeskHost(
            sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath,
            DeskState.Directories(),
            sp.GetRequiredService<ILogger<DeskHost>>()));
        return services;
    }
}
