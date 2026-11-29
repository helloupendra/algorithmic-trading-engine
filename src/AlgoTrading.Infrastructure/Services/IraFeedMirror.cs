using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services;

/// <summary>
/// A copy of every message the API sends to Telegram, posted to the owner's Ira feed as well (30 Nov 2026, the
/// owner: everything sent on Telegram goes to Ira's "Market" category too; Telegram stays for some days, then goes).
/// </summary>
/// <remarks>
/// <para>
/// Off unless <c>Ira:FeedUrl</c> and <c>Ira:FeedKey</c> are set (IRA_FEED_URL / IRA_FEED_KEY in .env, through
/// scripts/_gen_local_settings.py). Read at every message, like the Telegram settings, so a change needs no restart.
/// </para>
/// <para>
/// Fire and forget: <see cref="Mirror"/> only queues, and one pump posts with a short timeout and a few tries. It
/// can never hold, slow or fail the Telegram send beside it. The Python senders do the same through
/// messaging/ira_feed.py, with the same wire format.
/// </para>
/// </remarks>
public sealed class IraFeedMirror : IDisposable
{
    public const string HttpClientName = "ira-feed";
    public const int MaxQueued = 500;
    public const int Tries = 3;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(
        new BoundedChannelOptions(MaxQueued) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stopping = new();
    private int _started;

    public IraFeedMirror(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
        _delay = delay ?? Task.Delay;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_configuration["Ira:FeedUrl"]) &&
        !string.IsNullOrWhiteSpace(_configuration["Ira:FeedKey"]);

    /// <summary>The feed's section for a message that names none: the Telegram channel it was sent to.</summary>
    public static string SectionFor(TelegramChannel channel) => channel == TelegramChannel.System ? "System" : "Trades";

    /// <summary>"info", "warn" or "high" for a severity as the desk writes it (info, warning, critical, ...).</summary>
    public static string SeverityFor(string? severity)
    {
        var s = (severity ?? "").Trim().ToLowerInvariant();
        if (s is "critical" or "high" or "error" or "fatal") return "high";
        return s.StartsWith("warn", StringComparison.Ordinal) ? "warn" : "info";
    }

    /// <summary>The JSON body Ira's POST /v1/feed/ingest takes; the id is stable for the same message in the same second.</summary>
    public static Dictionary<string, string> Body(string section, string text, string severity, DateTimeOffset now,
        string category = "Market")
    {
        var ts = now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes($"{category}|{section}|{ts}|{text}"));
        return new Dictionary<string, string>
        {
            ["category"] = category,
            ["section"] = section,
            ["text"] = text.Length > 8000 ? text[..8000] : text,
            ["ts"] = ts,
            ["id"] = "openfno-api-" + Convert.ToHexString(hash)[..16].ToLowerInvariant(),
            ["severity"] = SeverityFor(severity),
        };
    }

    /// <summary>Queue one message. False when the feed is off or the text is empty. Never throws.</summary>
    public bool Mirror(string text, string section, string? severity = null)
    {
        try
        {
            var url = _configuration["Ira:FeedUrl"];
            var key = _configuration["Ira:FeedKey"];
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(text)) return false;
            if (!_queue.Writer.TryWrite(new Item(url, key, Body(section, text, severity ?? "info", DateTimeOffset.UtcNow)))) return false;
            if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(PumpAsync);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Ira feed: could not queue a message ({Type})", ex.GetType().Name);
            return false;
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(_stopping.Token))
                await PostAsync(item, _stopping.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One message, with retries; true on any 2xx. A 4xx other than 408/429 is not retried.</summary>
    public async Task<bool> PostAsync(Item item, CancellationToken cancellationToken)
    {
        var status = "";
        for (var attempt = 1; attempt <= Tries; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, item.Url)
                {
                    Content = JsonContent.Create(item.Body),
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", item.Key);
                using var client = _httpClientFactory.CreateClient(HttpClientName);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);
                using var response = await client.SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode) return true;
                var code = (int)response.StatusCode;
                status = code.ToString();
                if (code is >= 400 and < 500 and not 408 and not 429)
                {
                    _logger.LogWarning("Ira feed refused a {Section} message: HTTP {Status}", item.Body["section"], code);
                    return false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                status = ex.GetType().Name;   // never the message: it could carry the URL
            }
            if (attempt < Tries) await _delay(Pause, cancellationToken);
        }
        _logger.LogWarning("Ira feed: a {Section} message was not delivered ({Status})", item.Body["section"], status);
        return false;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    public sealed record Item(string Url, string Key, Dictionary<string, string> Body);
}
