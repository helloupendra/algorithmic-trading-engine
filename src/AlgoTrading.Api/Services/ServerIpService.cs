using System.Net;
using AlgoTrading.Infrastructure.Providers.Angel;
using AlgoTrading.Infrastructure.Providers.SimBroker;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services;

/// <summary>
/// The address this server calls the internet from: the one a broker sees,
/// and so the one to register as an app's static IP (Angel One's SmartAPI
/// refuses every other). Owner, 22 Dec 2026: "system mai ek section ... jaha
/// static ip dkh saku mai server ki".
/// </summary>
/// <remarks>
/// <para>
/// The machine cannot read its public address from its own network cards: on
/// a cloud VM they hold a private one, and the public IP is mapped at the
/// provider's edge. So three public "what is my IP" services are asked at
/// once, each within a few seconds, and the address most of them give is the
/// answer. Each one's own answer is reported too, so a disagreement shows.
/// They are sent nothing but the request itself.
/// </para>
/// <para>
/// The answer is kept for ten minutes, because a static IP does not move and
/// the page is opened rarely; <c>refresh</c> asks again at once. Beside it
/// stand the IPs the broker settings were registered with, and whether each
/// matches: a mismatch is the "refused" an operator would otherwise chase.
/// </para>
/// </remarks>
public sealed class ServerIpService
{
    /// <summary>
    /// Plain-text services that answer with the caller's address and nothing else, over IPv4 only: a broker
    /// registers an IPv4 address, and a source that may answer over IPv6 (ifconfig.me did on the office PC)
    /// would disagree with the others on a machine that has both.
    /// </summary>
    public static readonly IReadOnlyList<string> Sources =
    [
        "https://api.ipify.org",
        "https://checkip.amazonaws.com",
        "https://ipv4.icanhazip.com",
    ];

    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PerSourceBudget = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<AngelSettings> _angel;
    private readonly IOptionsMonitor<SimBrokerSettings> _simBroker;
    private readonly TimeProvider _clock;
    private readonly ILogger<ServerIpService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ServerIpLookup? _cached;

    public ServerIpService(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<AngelSettings> angel,
        IOptionsMonitor<SimBrokerSettings> simBroker,
        ILogger<ServerIpService> logger,
        TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _angel = angel;
        _simBroker = simBroker;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The server's public IP, each source's answer, and the registered IPs beside it.</summary>
    public async Task<ServerIpReport> GetAsync(bool refresh, CancellationToken cancellationToken)
    {
        var lookup = await LookupAsync(refresh, cancellationToken);
        return new ServerIpReport(
            Ip: lookup.Ip,
            CheckedUtc: lookup.CheckedUtc,
            CacheSeconds: (int)CacheFor.TotalSeconds,
            Agreed: lookup.Answers.Count(a => a.Ip is not null && a.Ip == lookup.Ip),
            Asked: lookup.Answers.Count,
            Answers: lookup.Answers,
            Registered: Registered(lookup.Ip));
    }

    private async Task<ServerIpLookup> LookupAsync(bool refresh, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var held = _cached;
        if (!refresh && held is not null && held.Ip is not null && now - held.CheckedUtc < CacheFor)
            return held;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            held = _cached;
            if (!refresh && held is not null && held.Ip is not null && _clock.GetUtcNow() - held.CheckedUtc < CacheFor)
                return held;

            var answers = await Task.WhenAll(Sources.Select(s => AskAsync(s, cancellationToken)));
            var ip = answers
                .Where(a => a.Ip is not null)
                .GroupBy(a => a.Ip!)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => Array.FindIndex(answers, a => a.Ip == g.Key))   // a tie goes to the first source listed
                .Select(g => g.Key)
                .FirstOrDefault();
            var lookup = new ServerIpLookup(ip, _clock.GetUtcNow(), answers);
            _cached = lookup;
            if (ip is null)
                _logger.LogWarning("Server IP: no source answered ({Errors}).", string.Join("; ", answers.Select(a => $"{a.Source}: {a.Error}")));
            return lookup;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ServerIpAnswer> AskAsync(string source, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PerSourceBudget);
        try
        {
            var client = _httpClientFactory.CreateClient(nameof(ServerIpService));
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            request.Headers.UserAgent.ParseAdd("curl/8");   // some such services answer a browser with a page, curl with the address
            using var response = await client.SendAsync(request, budget.Token);
            if (!response.IsSuccessStatusCode)
                return new ServerIpAnswer(source, null, $"HTTP {(int)response.StatusCode}");
            var text = (await response.Content.ReadAsStringAsync(budget.Token)).Trim();
            return IPAddress.TryParse(text, out var parsed) && text.Length <= 45
                ? new ServerIpAnswer(source, parsed.ToString(), null)
                : new ServerIpAnswer(source, null, "the answer was not an IP address");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ServerIpAnswer(source, null, $"no answer within {PerSourceBudget.TotalSeconds:0} s");
        }
        catch (HttpRequestException ex)
        {
            return new ServerIpAnswer(source, null, ex.Message);
        }
    }

    /// <summary>The static IPs the broker settings name, and whether each is the address seen now.</summary>
    private IReadOnlyList<RegisteredIp> Registered(string? ip)
    {
        RegisteredIp Row(string name, string setting, string? value)
        {
            var configured = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            bool? matches = configured is null || ip is null ? null : configured == ip;
            return new RegisteredIp(name, setting, configured, matches);
        }

        return
        [
            Row("Angel One (SmartAPI)", "ANGEL_STATIC_IP", _angel.CurrentValue.StaticIp),
            Row("OpenFNO broker (simulated)", "SIMBROKER_STATIC_IP", _simBroker.CurrentValue.StaticIp),
        ];
    }

    private sealed record ServerIpLookup(string? Ip, DateTimeOffset CheckedUtc, IReadOnlyList<ServerIpAnswer> Answers);
}

/// <summary>What <c>GET /api/System/server-ip</c> answers.</summary>
public sealed record ServerIpReport(
    string? Ip,
    DateTimeOffset CheckedUtc,
    int CacheSeconds,
    int Agreed,
    int Asked,
    IReadOnlyList<ServerIpAnswer> Answers,
    IReadOnlyList<RegisteredIp> Registered);

/// <summary>One source's answer: the address it saw, or why there is none.</summary>
public sealed record ServerIpAnswer(string Source, string? Ip, string? Error);

/// <summary>A broker's registered static IP (null when not set) and whether it is the server's.</summary>
public sealed record RegisteredIp(string Name, string Setting, string? Ip, bool? Matches);
