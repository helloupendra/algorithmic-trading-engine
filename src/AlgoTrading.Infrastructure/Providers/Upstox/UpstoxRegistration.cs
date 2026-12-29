using AlgoTrading.Application.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>
/// The Upstox connector registers itself, the same way every vendor does: a
/// vendor is its own folder plus this file, and the composition root never
/// learns what is inside it.
/// </summary>
public static class UpstoxRegistration
{
    public static IServiceCollection AddUpstoxProvider(
        this IServiceCollection services,
        IConfiguration configuration,
        ProviderCatalogSeed catalog,
        ProviderCredentialFallbacks credentialFallbacks)
    {
        var section = configuration.GetSection("Upstox");
        services.Configure<UpstoxSettings>(section);
        services.PostConfigure<UpstoxSettings>(s =>
        {
            // Environment variables as the fallback, for a host whose
            // appsettings.Local.json has no Upstox section.
            if (string.IsNullOrWhiteSpace(section["UserId"])) s.UserId = configuration["UPSTOX_USER_ID"] ?? s.UserId;
            if (string.IsNullOrWhiteSpace(section["RedirectUri"]) && Set(configuration["UPSTOX_REDIRECT_URI"]) is { } redirect) s.RedirectUri = redirect;

            var orders = section.GetSection("Orders");
            if (orders["Enabled"] is null && bool.TryParse(configuration["UPSTOX_ORDERS_ENABLED"], out bool enabled)) s.Orders.Enabled = enabled;
            if (orders["Product"] is null && Set(configuration["UPSTOX_ORDER_PRODUCT"]) is { } product) s.Orders.Product = product;
            if (orders["MaxLots"] is null && int.TryParse(configuration["UPSTOX_ORDER_MAX_LOTS"], out int lots) && lots > 0) s.Orders.MaxLots = lots;
            if (orders["AlgoName"] is null && Set(configuration["UPSTOX_ALGO_NAME"]) is { } algo) s.Orders.AlgoName = algo;
        });

        catalog.Add(UpstoxProvider.Descriptor);

        // Credentials saved from the console win; this is the appsettings/.env
        // fallback. The two encrypted fields every connector has hold the app's
        // API key and API secret.
        credentialFallbacks.Add(
            UpstoxProvider.Key,
            Set(section["ApiKey"]) ?? configuration["UPSTOX_API_KEY"] ?? string.Empty,
            Set(section["ApiSecret"]) ?? configuration["UPSTOX_API_SECRET"] ?? string.Empty,
            redirectUri: Set(section["RedirectUri"]) ?? Set(configuration["UPSTOX_REDIRECT_URI"]) ?? new UpstoxSettings().RedirectUri);

        // No request logging at all: the token travels in a header, and the
        // logging handler's request lines are one configuration change away
        // from api.log.
        services.AddHttpClient(UpstoxApiClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            .RemoveAllLoggers();

        // The daily browser sign-in: resolvable by name for the callback, and as
        // a login flow for the Connectors page's Connect button.
        services.AddScoped<UpstoxLoginFlow>();
        services.AddScoped<IProviderLoginFlow>(sp => sp.GetRequiredService<UpstoxLoginFlow>());

        // The account, read only.
        services.AddScoped<UpstoxApiClient>();

        // Orders: the day's instrument list (public files, kept in memory for
        // the day), the per-day count, and the client every order goes through.
        services.AddHttpClient(UpstoxInstruments.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(2);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UpstoxInstruments.UserAgent);
        });
        services.AddSingleton<UpstoxInstruments>();
        services.AddSingleton<UpstoxOrderCounter>();
        services.AddScoped<UpstoxOrderClient>();

        return services;
    }

    private static string? Set(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
