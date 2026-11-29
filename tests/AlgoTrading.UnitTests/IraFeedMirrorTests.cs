using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AlgoTrading.Api.Services;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// 30 Nov 2026, the owner: every message sent to Telegram goes to Ira's "Market" category too; Telegram stays for
/// some days, then goes. The copy is fire and forget, never holds the Telegram send, and keeps going without it.
/// </summary>
public class IraFeedMirrorTests
{
    private static IConfiguration Config(bool ira, bool telegram = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ira:FeedUrl"] = ira ? "https://ira.example.com/v1/feed/ingest" : null,
            ["Ira:FeedKey"] = ira ? "test-key" : null,
            ["Telegram:BotToken"] = telegram ? "123:abc" : null,
            ["Telegram:ChatId"] = telegram ? "-100111" : null,
        }).Build();

    [Fact]
    public void The_body_is_the_wire_format_ira_takes()
    {
        var body = IraFeedMirror.Body("Trades", "<b>Run started</b>", "warning", new DateTimeOffset(2026, 11, 30, 3, 45, 10, TimeSpan.Zero));
        Assert.Equal("Market", body["category"]);
        Assert.Equal("Trades", body["section"]);
        Assert.Equal("<b>Run started</b>", body["text"]);
        Assert.Equal("2026-11-30T03:45:10Z", body["ts"]);
        Assert.Equal("warn", body["severity"]);
        Assert.StartsWith("openfno-api-", body["id"]);
        // The same message in the same second has the same id: Ira takes a retry as a duplicate.
        Assert.Equal(body["id"], IraFeedMirror.Body("Trades", "<b>Run started</b>", "info", new DateTimeOffset(2026, 11, 30, 3, 45, 10, TimeSpan.Zero))["id"]);
    }

    [Theory]
    [InlineData("critical", "high")]
    [InlineData("High", "high")]
    [InlineData("warning", "warn")]
    [InlineData("info", "info")]
    [InlineData(null, "info")]
    public void Severities_map_to_three_levels(string? given, string expected)
        => Assert.Equal(expected, IraFeedMirror.SeverityFor(given));

    [Theory]
    [InlineData("risk", "Risk")]
    [InlineData("process", "System")]
    [InlineData("Connector", "System")]
    [InlineData("strategyrun", "Trades")]
    [InlineData(null, "Trades")]
    public void Alert_sources_have_their_section(string? source, string section)
        => Assert.Equal(section, AlertSubscriberService.IraSectionFor(source));

    [Fact]
    public void Off_without_a_url_and_key()
    {
        var http = new Recorder();
        var mirror = new IraFeedMirror(new Factory(http), Config(ira: false), NullLogger.Instance);
        Assert.False(mirror.IsConfigured);
        Assert.False(mirror.Mirror("text", "Trades"));
    }

    [Fact]
    public async Task A_message_is_posted_with_the_key_and_retried_after_a_server_error()
    {
        var http = new Recorder(HttpStatusCode.InternalServerError, HttpStatusCode.Accepted);
        var mirror = new IraFeedMirror(new Factory(http), Config(ira: true), NullLogger.Instance, (_, _) => Task.CompletedTask);
        var item = new IraFeedMirror.Item("https://ira.example.com/v1/feed/ingest", "test-key",
            IraFeedMirror.Body("Risk", "Day stop hit", "critical", DateTimeOffset.UtcNow));
        Assert.True(await mirror.PostAsync(item, CancellationToken.None));
        Assert.Equal(2, http.Requests.Count);
        var (auth, json) = http.Requests.Last();
        Assert.Equal("Bearer test-key", auth);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("Risk", doc.RootElement.GetProperty("section").GetString());
        Assert.Equal("high", doc.RootElement.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task A_refusal_is_not_retried()
    {
        var http = new Recorder(HttpStatusCode.Unauthorized);
        var mirror = new IraFeedMirror(new Factory(http), Config(ira: true), NullLogger.Instance, (_, _) => Task.CompletedTask);
        var item = new IraFeedMirror.Item("https://ira.example.com/v1/feed/ingest", "wrong",
            IraFeedMirror.Body("Trades", "x", "info", DateTimeOffset.UtcNow));
        Assert.False(await mirror.PostAsync(item, CancellationToken.None));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task The_sender_copies_to_ira_even_with_telegram_switched_off()
    {
        var http = new Recorder(HttpStatusCode.Accepted);
        using var sender = new TelegramSender(new Factory(http), Config(ira: true, telegram: false), NullLogger<TelegramSender>.Instance);
        Assert.False(await sender.SendHtmlAsync("<b>Position opened</b>", TelegramChannel.Trades));
        for (var i = 0; i < 100 && http.Requests.IsEmpty; i++) await Task.Delay(20);
        var (_, json) = Assert.Single(http.Requests);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("Trades", doc.RootElement.GetProperty("section").GetString());
        Assert.Equal("<b>Position opened</b>", doc.RootElement.GetProperty("text").GetString());
    }

    private sealed class Recorder(params HttpStatusCode[] answers) : HttpMessageHandler
    {
        private int _next;
        public ConcurrentQueue<(string? Auth, string Json)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((request.Headers.Authorization?.ToString(), json));
            var i = Interlocked.Increment(ref _next) - 1;
            var code = answers.Length == 0 ? HttpStatusCode.Accepted : answers[Math.Min(i, answers.Length - 1)];
            return new HttpResponseMessage(code);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
