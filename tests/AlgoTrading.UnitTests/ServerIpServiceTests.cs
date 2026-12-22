using System.Net;
using AlgoTrading.Api.Services;
using AlgoTrading.Infrastructure.Providers.Angel;
using AlgoTrading.Infrastructure.Providers.SimBroker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AlgoTrading.UnitTests;

public class ServerIpServiceTests
{
    private const string Ipify = "https://api.ipify.org";
    private const string Amazon = "https://checkip.amazonaws.com";
    private const string Ifconfig = "https://ipv4.icanhazip.com";

    private sealed class Answers : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> By = new();
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var url = request.RequestUri!.ToString().TrimEnd('/');
            return By.TryGetValue(url, out var answer)
                ? Task.FromResult(answer())
                : throw new HttpRequestException("no route to host");
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static HttpResponseMessage Text(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body) };

    private static (ServerIpService Service, Answers Http, Clock Clock) Make(string angelIp = "", string simIp = "")
    {
        var http = new Answers();
        var clock = new Clock(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var service = new ServerIpService(new Factory(http),
            new Monitor<AngelSettings>(new AngelSettings { StaticIp = angelIp }),
            new Monitor<SimBrokerSettings>(new SimBrokerSettings { StaticIp = simIp }),
            NullLogger<ServerIpService>.Instance, clock);
        return (service, http, clock);
    }

    [Fact]
    public async Task All_three_agree_the_address_is_theirs_and_a_newline_is_trimmed()
    {
        var (service, http, _) = Make();
        http.By[Ipify] = () => Text("203.0.113.7");
        http.By[Amazon] = () => Text("203.0.113.7\n");
        http.By[Ifconfig] = () => Text("203.0.113.7");

        var report = await service.GetAsync(refresh: false, CancellationToken.None);

        Assert.Equal("203.0.113.7", report.Ip);
        Assert.Equal(3, report.Agreed);
        Assert.Equal(3, report.Asked);
        Assert.All(report.Answers, a => Assert.Null(a.Error));
    }

    [Fact]
    public async Task One_source_down_and_one_answering_a_page_the_working_one_still_gives_the_address()
    {
        var (service, http, _) = Make();
        http.By[Ipify] = () => Text("<html>busy</html>");
        http.By[Amazon] = () => Text("198.51.100.4");
        // icanhazip has no route: it throws

        var report = await service.GetAsync(refresh: false, CancellationToken.None);

        Assert.Equal("198.51.100.4", report.Ip);
        Assert.Equal(1, report.Agreed);
        Assert.Equal("the answer was not an IP address", report.Answers.Single(a => a.Source == Ipify).Error);
        Assert.Equal("no route to host", report.Answers.Single(a => a.Source == Ifconfig).Error);
    }

    [Fact]
    public async Task Two_against_one_the_majority_wins_and_the_odd_answer_is_still_shown()
    {
        var (service, http, _) = Make();
        http.By[Ipify] = () => Text("192.0.2.1");
        http.By[Amazon] = () => Text("203.0.113.7");
        http.By[Ifconfig] = () => Text("203.0.113.7");

        var report = await service.GetAsync(refresh: false, CancellationToken.None);

        Assert.Equal("203.0.113.7", report.Ip);
        Assert.Equal(2, report.Agreed);
        Assert.Equal("192.0.2.1", report.Answers.Single(a => a.Source == Ipify).Ip);
    }

    [Fact]
    public async Task No_source_answers_the_address_is_unknown_never_made_up()
    {
        var (service, http, _) = Make(angelIp: "203.0.113.7");
        http.By[Ipify] = () => Text("", HttpStatusCode.ServiceUnavailable);

        var report = await service.GetAsync(refresh: false, CancellationToken.None);

        Assert.Null(report.Ip);
        Assert.Equal(0, report.Agreed);
        Assert.Equal("HTTP 503", report.Answers.Single(a => a.Source == Ipify).Error);
        Assert.Null(report.Registered.Single(r => r.Setting == "ANGEL_STATIC_IP").Matches);
    }

    [Fact]
    public async Task The_answer_is_kept_ten_minutes_and_refresh_asks_again()
    {
        var (service, http, clock) = Make();
        http.By[Ipify] = () => Text("203.0.113.7");
        http.By[Amazon] = () => Text("203.0.113.7");
        http.By[Ifconfig] = () => Text("203.0.113.7");

        await service.GetAsync(false, CancellationToken.None);
        Assert.Equal(3, http.Calls);
        clock.Advance(TimeSpan.FromMinutes(9));
        await service.GetAsync(false, CancellationToken.None);
        Assert.Equal(3, http.Calls);
        await service.GetAsync(true, CancellationToken.None);
        Assert.Equal(6, http.Calls);
        clock.Advance(TimeSpan.FromMinutes(11));
        await service.GetAsync(false, CancellationToken.None);
        Assert.Equal(9, http.Calls);
    }

    [Fact]
    public async Task A_registered_static_ip_says_whether_it_is_the_servers_and_an_unset_one_says_nothing()
    {
        var (service, http, _) = Make(angelIp: " 10.20.30.40 ");
        http.By[Ipify] = () => Text("203.0.113.7");
        http.By[Amazon] = () => Text("203.0.113.7");
        http.By[Ifconfig] = () => Text("203.0.113.7");

        var report = await service.GetAsync(false, CancellationToken.None);

        var angel = report.Registered.Single(r => r.Setting == "ANGEL_STATIC_IP");
        Assert.Equal("10.20.30.40", angel.Ip);
        Assert.False(angel.Matches);
        var sim = report.Registered.Single(r => r.Setting == "SIMBROKER_STATIC_IP");
        Assert.Null(sim.Ip);
        Assert.Null(sim.Matches);

        var (same, http2, _) = Make(angelIp: "203.0.113.7");
        http2.By[Ipify] = () => Text("203.0.113.7");
        Assert.True((await same.GetAsync(false, CancellationToken.None)).Registered.Single(r => r.Setting == "ANGEL_STATIC_IP").Matches);
    }
}
