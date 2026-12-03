using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AlgoTrading.Api.Services.AgentMemory;
using AlgoTrading.Api.Services.AiActions;
using AlgoTrading.Api.Services.AiVoice;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Ai;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.AiTelegram;

/// <summary>A code the console hands the owner, sent to the bot as "/pair CODE" to link their Telegram account.</summary>
public sealed record TelegramPairingCode(string Code, string ForUser, DateTime ExpiresUtc);

/// <summary>What became of a <c>/pair</c> attempt.</summary>
public enum TelegramPairOutcome { Linked, Wrong, Locked }

/// <summary>
/// Codes waiting to be sent to the bot. In memory: a code outlives neither ten minutes nor a restart.
/// </summary>
/// <remarks>
/// <para>
/// A code is eight characters from 32 that cannot be misread (no 0/O, 1/I), one per admin: about 10^12 values, where
/// the six digits used until 24 Nov 2026 were 900,000. <c>/pair</c> is the one command a stranger's message reaches,
/// and a hit links the stranger as an owner of the desk's assistant.
/// </para>
/// <para>
/// Wrong attempts are counted. One Telegram account gets <see cref="MaxWrongPerSender"/> and is then ignored for
/// <see cref="LockFor"/>; <see cref="MaxWrongTotal"/> wrong attempts from anyone drop every outstanding code, so many
/// accounts guessing together cannot keep going either. The owner then makes a new code on the console.
/// </para>
/// </remarks>
public sealed class TelegramPairing(TimeProvider? time = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int CodeLength = 8;
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int MaxWrongPerSender = 5;
    public const int MaxWrongTotal = 20;
    public static readonly TimeSpan LockFor = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, TelegramPairingCode> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, (int Count, DateTime Since)> _wrong = new();
    private readonly object _totalLock = new();
    private int _wrongTotal;

    public TelegramPairingCode Create(string forUser)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var old in _codes.Where(kv => kv.Value.ExpiresUtc <= now || kv.Value.ForUser == forUser)) _codes.TryRemove(old.Key, out _);
        string code = RandomNumberGenerator.GetString(Alphabet, CodeLength);
        var entry = new TelegramPairingCode(code, forUser, now + Lifetime);
        _codes[code] = entry;
        return entry;
    }

    /// <summary>
    /// A <c>/pair</c> from one Telegram account: the console user a live code was made for (the code is used up), a
    /// wrong code (counted), or nothing at all while that account is locked out.
    /// </summary>
    public (TelegramPairOutcome Outcome, string? ForUser) Attempt(long telegramUserId, string code)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_wrong.TryGetValue(telegramUserId, out var wrong) && wrong.Count >= MaxWrongPerSender && now - wrong.Since < LockFor)
        {
            return (TelegramPairOutcome.Locked, null);
        }

        string normalized = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized.Length == CodeLength && _codes.TryRemove(normalized, out var entry) && entry.ExpiresUtc > now)
        {
            _wrong.TryRemove(telegramUserId, out _);
            return (TelegramPairOutcome.Linked, entry.ForUser);
        }

        _wrong.AddOrUpdate(telegramUserId, _ => (1, now),
            (_, w) => now - w.Since >= LockFor ? (1, now) : (w.Count + 1, w.Since));
        lock (_totalLock)
        {
            if (++_wrongTotal >= MaxWrongTotal)
            {
                _codes.Clear();
                _wrongTotal = 0;
            }
        }
        return (TelegramPairOutcome.Wrong, null);
    }
}

/// <summary>A Telegram account linked to a console user, as the settings table keeps it.</summary>
public sealed record TelegramOwner(long TelegramUserId, string ConsoleUser, string TelegramName, DateTime LinkedUtc);

/// <summary>
/// The Desk Assistant on Telegram, for its owner only: questions sent to the
/// desk's bot in a private chat are answered as on the Assistant tab.
/// </summary>
/// <remarks>
/// <para>
/// Only a linked account is answered. The console hands its admin a
/// eight-character code (AI → Assistant); sent to the bot as <c>/pair CODE</c>
/// within ten minutes, it links that Telegram account to that console user,
/// kept in <c>system_settings</c> (<c>ai.telegram.owner.&lt;id&gt;</c>).
/// Anyone else gets one line to /start and nothing else, and group chats
/// are ignored: the bot also posts the desk's notices to groups.
/// </para>
/// <para>
/// Each question goes through <see cref="AiGateway"/> as the Desk Assistant
/// (source <c>telegram</c>), so it has the Assistant's tools, switch, rate
/// limit and audit row. A chat keeps its last few turns for half an hour so a
/// follow-up works; <c>/new</c> starts over. The bot shows "typing…" while
/// the model thinks, and the answer arrives as Telegram HTML with the model,
/// the seconds and the call number under it.
/// </para>
/// <para>
/// Updates are read by long polling (getUpdates). Only one poller may read a
/// bot: nothing else on the desk reads this one (checked 30 Sep), and the
/// offset is kept in settings so a restart does not answer twice.
/// </para>
/// <para>
/// It is also where the owner teaches the Assistant from the phone
/// (<see cref="AiMemoryService"/>): 👍 and 👎 under every answer, a reply to
/// the bot's "what should it have said?" as a correction, <c>/remember</c>,
/// <c>/forget</c> and <c>/memory</c>, and Approve or Reject on each lesson
/// the daily check proposes. Buttons pressed by anyone but a linked owner do
/// nothing.
/// </para>
/// <para>
/// The owner can talk with the other agents too (<see cref="AgentCommands"/>):
/// <c>/trader …</c>, <c>/reviewer …</c>, <c>/news …</c>, <c>/incident …</c>, the
/// desk analysts' <c>/technical …</c>, <c>/options …</c>, <c>/macro …</c> or
/// <c>/fundamental …</c>, and <c>/data …</c>, <c>/compliance …</c> or <c>/research …</c>
/// asks that agent as itself, its chat persona with the tools that read its own
/// work. The chat stays with it, so a follow-up needs no prefix, until
/// <c>/assistant</c>, <c>/new</c> or half an hour of quiet brings back the Desk
/// Assistant. <c>/remember</c> and <c>/memory</c> are the chat's agent's, and a
/// correction is the answered call's agent's.
/// </para>
/// <para>
/// A linked owner may also speak ("Ira", <see cref="TelegramVoice"/>): a voice
/// note, or an OGG or WAV audio file (MP3 too while Voxtral writes them down),
/// of at most two minutes and 2 MB, is written down, the bot replies with what
/// it heard, and the transcript is then
/// handled exactly as typed text, an agent's prefix word included ("Trader, why
/// …?" is <c>/trader why …?</c>). The answer comes as text and, when Amazon Polly
/// may be asked, as a short voice reply after it. A stranger's voice note gets
/// nothing, as a stranger's question does.
/// </para>
/// <para>
/// Ira also speaks first (<see cref="IraAlertService"/>): its alerts and briefings
/// go through this bot to each linked owner's chat, and <c>/alerts on</c>,
/// <c>/alerts off</c> and <c>/alerts</c> set and show the owner's own switch.
/// </para>
/// <para>
/// Ira's actions (<see cref="IraActions"/>): when the Desk Assistant proposes one,
/// the bot sends the summary code wrote and "Type your PIN to confirm, or /cancel."
/// A typed message of 4 to 8 digits is handled here, before any model: the bot
/// deletes it, checks it, carries the chat's pending action out and says what
/// happened. It confirms only the action whose PIN request Telegram took for
/// this chat: one the owner was never shown (the answer failed, the request was
/// refused, the API restarted) is cancelled, and the owner is told that nothing
/// waits. A voice note never confirms anything: its transcript is a question.
/// <c>/pin</c> sets or changes the PIN (the message is deleted) and
/// <c>/cancel</c> drops the action waiting.
/// </para>
/// </remarks>
public sealed class TelegramAssistant(
    IServiceScopeFactory scopes,
    IHttpClientFactory http,
    IConfiguration configuration,
    TelegramPairing pairing,
    IOptionsMonitor<AiSettings> settings,
    ILogger<TelegramAssistant> logger,
    TimeProvider? time = null,
    TelegramVoice? voice = null) : BackgroundService, IAiLessonNotifier
{
    public const string HttpClientName = "telegram-assistant";
    public const string OffsetKey = "ai.telegram.offset";
    public const string OwnerPrefix = AlgoTrading.Infrastructure.Services.UserAdminService.TelegramOwnerPrefix;
    public const int HistoryMessages = 8;
    public static readonly TimeSpan HistoryIdle = TimeSpan.FromMinutes(30);

    /// <summary>The short commands that pick who answers, and what the bot calls each; the Desk Assistant by default.</summary>
    public static readonly IReadOnlyList<(string Command, string Agent, string Name)> AgentCommands =
    [
        ("/assistant", AiCatalog.DeskAssistant, "Assistant"),
        ("/trader", AiCatalog.AiTrader, "AI Trader"),
        ("/reviewer", AiCatalog.TradeReviewer, "Trade Reviewer"),
        ("/news", AiCatalog.NewsAnalyst, "News Analyst"),
        ("/incident", AiCatalog.IncidentExplainer, "Incident Explainer"),
        ("/technical", AiCatalog.TechnicalAnalyst, "Technical Analyst"),
        ("/options", AiCatalog.OptionsAnalyst, "Options Analyst"),
        ("/macro", AiCatalog.MacroAnalyst, "Macro Analyst"),
        ("/fundamental", AiCatalog.FundamentalAnalyst, "Fundamental Analyst"),
        ("/data", AiCatalog.DataCurator, "Data Curator"),
        ("/compliance", AiCatalog.ComplianceTriage, "Compliance Triage"),
        ("/research", AiCatalog.StrategyResearcher, "Strategy Researcher"),
    ];

    private const string AgentHelp =
        "/trader, /reviewer, /news, /incident, /technical, /options, /macro, /fundamental, /data, /compliance or /research before a question asks that agent; /assistant comes back.";

    /// <summary>The line about Ira's alerts (<see cref="IraAlertService"/>) in the help the bot gives.</summary>
    private const string AlertsHelp = "/alerts on or /alerts off turns my spoken alerts and briefings on or off for you.";

    /// <summary>The line about Ira's actions (<see cref="IraActions"/>) in the help the bot gives.</summary>
    private const string ActionsHelp = "I can also stop or start a run, square off manual positions, close everything in an account or switch an agent once you confirm with your PIN: /pin 1234 sets it, /cancel drops an action waiting for it.";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Each chat's agent and its last turns with it: a new agent starts a new conversation.</summary>
    private readonly ConcurrentDictionary<long, (string Agent, List<AiMessage> Turns, DateTime LastUtc)> _history = new();

    /// <summary>The bot's "what should it have said?" prompts by message id: a reply to one is a correction of that call.</summary>
    private readonly ConcurrentDictionary<long, (long CallId, DateTime AskedUtc)> _corrections = new();

    /// <summary>
    /// Each chat's action whose "Type your PIN" message Telegram took: a typed PIN confirms only that one. In memory, so
    /// after a restart a waiting action is refused (and cancelled) rather than confirmed unseen.
    /// </summary>
    private readonly ConcurrentDictionary<long, long> _offered = new();

    /// <summary>How long a "what should it have said?" prompt takes a reply.</summary>
    public static readonly TimeSpan CorrectionWindow = TimeSpan.FromHours(6);
    private bool _conflictLogged;

    private string? _botUsername;

    private string? Token => configuration["Telegram:BotToken"];

    /// <summary>The bot's @username (from getMe, kept once read), for the console's "send /pair CODE to …"; null when it cannot be read.</summary>
    public async Task<string?> BotUsernameAsync(CancellationToken cancellationToken)
    {
        if (_botUsername is not null || string.IsNullOrWhiteSpace(Token)) return _botUsername;
        try
        {
            using var response = await http.CreateClient(HttpClientName).GetAsync($"https://api.telegram.org/bot{Token}/getMe", cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            _botUsername = root?["result"]?["username"]?.GetValue<string>();
            return _botUsername;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public bool Enabled => settings.CurrentValue.TelegramAssistantEnabled && !string.IsNullOrWhiteSpace(Token) && settings.CurrentValue.ProviderConfigured;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), _time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (!Enabled)
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), _time, stoppingToken);
                    continue;
                }

                try
                {
                    await PollOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Telegram assistant: reading updates failed ({Type}); trying again in 10 s", ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(10), _time, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The API is stopping.
        }
    }

    /// <summary>One long poll and the updates it brought. Public for tests.</summary>
    public async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        long offset = await ReadOffsetAsync(cancellationToken);
        var client = http.CreateClient(HttpClientName);
        using var response = await client.GetAsync(
            $"https://api.telegram.org/bot{Token}/getUpdates?timeout=50&offset={offset}&allowed_updates=%5B%22message%22%2C%22callback_query%22%5D", cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            if (!_conflictLogged) logger.LogWarning("Telegram assistant: another program is reading this bot's updates; waiting");
            _conflictLogged = true;
            await Task.Delay(TimeSpan.FromMinutes(1), _time, cancellationToken);
            return;
        }

        response.EnsureSuccessStatusCode();
        _conflictLogged = false;
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (root?["result"] is not JsonArray updates || updates.Count == 0) return;

        long next = offset;
        foreach (var update in updates.OfType<JsonObject>())
        {
            next = Math.Max(next, (update["update_id"]?.GetValue<long>() ?? 0) + 1);
            // Kept before answering: a question that crashes the handler is not asked again and again.
            await SaveOffsetAsync(next, cancellationToken);
            if (update["message"] is JsonObject message) await HandleAsync(message, cancellationToken);
            else if (update["callback_query"] is JsonObject press) await HandleButtonAsync(press, cancellationToken);
        }
    }

    /// <summary>One message to the bot. Public for tests.</summary>
    public async Task HandleAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (message["chat"]?["type"]?.GetValue<string>() != "private") return;
        long chatId = message["chat"]!["id"]!.GetValue<long>();
        long userId = message["from"]?["id"]?.GetValue<long>() ?? 0;
        string text = (message["text"]?.GetValue<string>() ?? string.Empty).Trim();
        string name = message["from"]?["username"]?.GetValue<string>() is { Length: > 0 } handle ? "@" + handle
            : message["from"]?["first_name"]?.GetValue<string>() ?? userId.ToString(CultureInfo.InvariantCulture);
        var audio = TelegramAudio.Of(message);
        var forwarded = ForwardedChannel(message);
        if (userId == 0 || (text.Length == 0 && audio is null && forwarded is null)) return;

        var owners = await OwnersAsync(cancellationToken);
        var owner = owners.FirstOrDefault(o => o.TelegramUserId == userId);

        if (text.StartsWith("/pair", StringComparison.OrdinalIgnoreCase))
        {
            var (outcome, consoleUser) = pairing.Attempt(userId, text[5..]);
            if (outcome == TelegramPairOutcome.Locked)
            {
                await SendAsync(chatId, "Too many wrong codes. Try again in an hour.", cancellationToken);
                return;
            }
            if (consoleUser is null)
            {
                await SendAsync(chatId, "That code is not valid or has expired. Make a new one on openfno.com: AI → Assistant → Link Telegram.", cancellationToken);
                return;
            }

            await LinkAsync(userId, consoleUser, name, cancellationToken);
            await SendAsync(chatId, $"Linked to {consoleUser}. Ask anything about the desk: runs, P&L, positions, the option chain, incidents, the docs. /new starts a new conversation. {AgentHelp} {AlertsHelp} {ActionsHelp}", cancellationToken);
            return;
        }

        if (owner is null)
        {
            // Strangers get one line to /start and nothing else; a stranger's voice note gets nothing at all.
            if (text.StartsWith("/start", StringComparison.OrdinalIgnoreCase)) await SendAsync(chatId, "This bot is private.", cancellationToken);
            return;
        }

        // A post forwarded from a channel: the owner is finding the channel's id, to send the news there.
        if (forwarded is { } channel)
        {
            await SendAsync(chatId, NewsChannelFound(channel.Id, channel.Title), cancellationToken);
            return;
        }

        // Someone else's words, forwarded by the owner: a command or a PIN in them is not his to have typed. Without
        // this, a message ending "/remember …" or "/newschannel …" that he forwarded to ask about it ran as his own
        // command, and digits in it were tried as his PIN against the waiting action.
        if (IsForwarded(message) && (text.StartsWith('/') || IsActionMessage(text)))
        {
            await SendAsync(chatId, ForwardedCommandText, cancellationToken);
            return;
        }

        if (audio is not null)
        {
            await VoiceAsync(message, chatId, userId, owner, audio, cancellationToken);
            return;
        }

        // A typed PIN, /pin or /cancel: handled here, before any model is asked, so a PIN never reaches one.
        if (IsActionMessage(text))
        {
            await ActionMessageAsync(message, chatId, owner, text, cancellationToken);
            return;
        }

        await RespondAsync(message, chatId, userId, owner, text, spoken: false, cancellationToken);
    }

    /// <summary>Whether typed text is for Ira's actions: a bare PIN (4 to 8 digits), <c>/pin …</c> or <c>/cancel</c>.</summary>
    public static bool IsActionMessage(string text) => IraPin.IsShape(text) || IsCommand(text, "/pin") || IsCommand(text, "/cancel");

    /// <summary>
    /// A typed PIN, <c>/pin …</c> or <c>/cancel</c> from a linked owner. A message that may hold a PIN is deleted from
    /// the chat first (Telegram lets a bot delete what it was sent in a private chat), whatever comes of it.
    /// </summary>
    private async Task ActionMessageAsync(JsonObject message, long chatId, TelegramOwner owner, string text, CancellationToken cancellationToken)
    {
        if (!IsCommand(text, "/cancel") && message["message_id"]?.GetValue<long>() is long messageId and > 0)
        {
            await CallApiAsync("deleteMessage", new JsonObject { ["chat_id"] = chatId, ["message_id"] = messageId }, cancellationToken);
        }

        string reply;
        string? outcome = null;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var actions = scope.ServiceProvider.GetService<IraActions>();
            var ira = actions is null ? null : await actions.OwnerAsync(owner.ConsoleUser, cancellationToken);
            if (actions is null)
            {
                reply = "Actions are not available on this desk.";
            }
            else if (ira is null)
            {
                reply = $"Actions are for an active admin's account, and {owner.ConsoleUser} is not one.";
            }
            else if (IsCommand(text, "/pin"))
            {
                reply = await PinCommandAsync(actions, ira, AfterCommand(text, "/pin"), cancellationToken);
            }
            else if (IsCommand(text, "/cancel"))
            {
                var pending = await actions.PendingAsync(ActionConversation(chatId), ira.UserId, cancellationToken);
                reply = pending is null
                    ? "Nothing is waiting to be confirmed."
                    : (await actions.CancelAsync(pending.Id, ira, AiActionChannel.Telegram, cancellationToken)).Message;
            }
            else
            {
                (reply, outcome) = await ConfirmAsync(actions, ira, chatId, text, cancellationToken);
            }
        }

        await SendAsync(chatId, reply, cancellationToken);

        // The conversation knows what was done, so a follow-up ("and now?") is answered from it.
        if (outcome is not null && _history.TryGetValue(chatId, out var h) && h.Turns.Count > 0 && h.Turns[^1].Role == "assistant")
        {
            var turns = h.Turns.ToList();
            turns[^1] = new AiMessage("assistant", turns[^1].Content + "\n\n[" + outcome + "]");
            _history[chatId] = (h.Agent, turns, h.LastUtc);
        }
    }

    /// <summary>The conversation a Telegram chat's actions are kept under: the chat's own, as its questions are.</summary>
    public static string ActionConversation(long chatId) => $"tg-{chatId}";

    /// <summary>
    /// A typed PIN: the chat's pending action confirmed and carried out, or why not. Only the action whose PIN request
    /// this bot delivered to the chat is confirmed; a pending one the owner was never shown (its answer failed, the
    /// request was not sent, the API restarted) is cancelled unconfirmed, before the PIN is even checked. The second
    /// value is what was done, for the conversation.
    /// </summary>
    private async Task<(string Reply, string? Outcome)> ConfirmAsync(IraActions actions, IraOwner ira, long chatId, string pin, CancellationToken cancellationToken)
    {
        if (!actions.Enabled) return (IraActions.OffText, null);
        var pending = await actions.PendingAsync(ActionConversation(chatId), ira.UserId, cancellationToken);
        if (pending is null)
        {
            var latest = await actions.LatestAsync(ActionConversation(chatId), ira.UserId, cancellationToken);
            return (latest?.Status == AiActionStatus.Expired
                ? $"No action is waiting for a PIN: {IraActionText.Expired(latest)} I deleted your message."
                : "No action is waiting for a PIN. I deleted your message.", null);
        }

        if (!_offered.TryGetValue(chatId, out long shown) || shown != pending.Id)
        {
            var withdrawn = await actions.WithdrawAsync(pending.Id, ira, AiActionChannel.Telegram, "its PIN request never reached the Telegram chat.", cancellationToken);
            logger.LogInformation("Telegram assistant: a PIN met action #{Id}, which was never shown in the chat; {Kind}", pending.Id, withdrawn.Kind);
            return (withdrawn.Kind == IraConfirmKind.Cancelled ? withdrawn.Message + " I deleted your message." : withdrawn.Message, null);
        }

        var result = await actions.ConfirmAsync(pending.Id, ira, pin, AiActionChannel.Telegram, cancellationToken);
        return result.Kind is IraConfirmKind.Executed or IraConfirmKind.Failed
            ? (result.Message, $"Action #{pending.Id}: {result.Message}")
            : (result.Message, null);
    }

    /// <summary><c>/pin</c>, <c>/pin 1234</c> or <c>/pin old new</c>: whether a PIN is set, set one, or change it.</summary>
    private static async Task<string> PinCommandAsync(IraActions actions, IraOwner ira, string argument, CancellationToken cancellationToken)
    {
        string[] parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool has = await actions.HasPinAsync(ira.UserId, cancellationToken);
        if (parts.Length == 0)
        {
            return has
                ? "Your Action PIN is set. Change it with /pin <old> <new>; I delete the message."
                : "No Action PIN yet. Set one with /pin 1234 (4 to 8 digits): I ask for it before I stop or start a run, square off, close an account or switch an agent.";
        }

        if (parts.Length > 2) return IraActionText.PinUsage;
        if (parts.Length == 1 && has) return "A PIN is already set: change it with /pin <old> <new>. I deleted your message.";
        if (parts.Length == 2 && !has) return "No PIN is set yet: set one with /pin 1234. I deleted your message.";

        var (change, left, lockedUntil) = parts.Length == 1
            ? await actions.SetPinAsync(ira, parts[0], null, requireCurrent: true, "Telegram", cancellationToken)
            : await actions.SetPinAsync(ira, parts[1], parts[0], requireCurrent: true, "Telegram", cancellationToken);
        return change switch
        {
            IraPinChange.Set => "PIN set, and your message deleted. I ask for it before I act on the desk.",
            IraPinChange.Changed => "PIN changed, and your message deleted.",
            IraPinChange.WrongCurrent => IraActionText.WrongPin(left, lockedUntil).Replace("Nothing was done.", "The PIN is unchanged.", StringComparison.Ordinal),
            IraPinChange.Locked => IraActionText.Locked(lockedUntil ?? DateTime.UtcNow) + " The PIN is unchanged.",
            IraPinChange.NeedCurrent => "A PIN is already set: change it with /pin <old> <new>.",
            _ => IraActionText.PinUsage,
        };
    }

    /// <summary>
    /// A linked owner's text, typed or heard: a command, a correction, or a question for the chat's agent. A voice
    /// note's transcript comes here as typed text (<see cref="VoiceText.AsTyped"/>), and its answer is spoken too.
    /// </summary>
    private async Task RespondAsync(JsonObject message, long chatId, long userId, TelegramOwner owner, string text, bool spoken, CancellationToken cancellationToken)
    {
        // "/trader why did you buy?" asks the AI Trader, and the chat stays with it; "/trader" alone switches to it.
        foreach (var (command, agentKey, agentName) in AgentCommands)
        {
            if (!IsCommand(text, command)) continue;
            string rest = AfterCommand(text, command);
            if (rest.Length == 0)
            {
                _history[chatId] = (agentKey, [], _time.GetUtcNow().UtcDateTime);
                await SendAsync(chatId, agentKey == AiCatalog.DeskAssistant
                    ? "Talking with the Desk Assistant. Ask about the desk."
                    : $"Talking with the {agentName}: questions go to it until /assistant, /new or half an hour of quiet. Ask it about its own work.", cancellationToken);
                return;
            }

            await AskAsync(chatId, owner, agentKey, rest.Length <= 4000 ? rest : rest[..4000], spoken, cancellationToken);
            return;
        }

        if (IsCommand(text, "/new") || IsCommand(text, "/start"))
        {
            _history.TryRemove(chatId, out _);
            await SendAsync(chatId, $"New conversation. Ask about the desk. {AgentHelp} {AlertsHelp} {ActionsHelp}", cancellationToken);
            return;
        }

        if (text.StartsWith("/unlink", StringComparison.OrdinalIgnoreCase))
        {
            await UnlinkAsync(userId, cancellationToken);
            _history.TryRemove(chatId, out _);
            await SendAsync(chatId, "Unlinked. This chat no longer reaches the desk.", cancellationToken);
            return;
        }

        // A reply to "what should it have said?" is the correction of that answer.
        if (message["reply_to_message"]?["message_id"]?.GetValue<long>() is long repliedTo
            && _corrections.TryGetValue(repliedTo, out var pending)
            && _time.GetUtcNow().UtcDateTime - pending.AskedUtc < CorrectionWindow
            && !text.StartsWith('/'))
        {
            _corrections.TryRemove(repliedTo, out _);
            await MemoryAsync(chatId, async memory =>
            {
                var (_, saved) = await memory.FeedbackAsync(pending.CallId, -1, text, owner.ConsoleUser, "telegram", cancellationToken);
                return $"Saved as correction M{saved!.Id}. The {NameOf(saved.AgentKey)} reads it from the next question. /forget {saved.Id} takes it out.";
            }, cancellationToken);
            return;
        }

        if (IsCommand(text, "/name"))
        {
            string wanted = string.Join(' ', AfterCommand(text, "/name").Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (wanted.Length == 0)
            {
                await SendAsync(chatId, $"My name is {await VoiceNameAsync(cancellationToken)}. Give me another with /name, for example: /name Ira.", cancellationToken);
            }
            else if (!VoiceText.IsName(wanted))
            {
                await SendAsync(chatId, "A name is 2 to 20 letters, words separated by single spaces: for example /name Ira.", cancellationToken);
            }
            else if (voice is null)
            {
                await SendAsync(chatId, "Voice notes are switched off on this desk, so there is no name to change.", cancellationToken);
            }
            else
            {
                await voice.Voice.SetNameAsync(wanted, owner.ConsoleUser, "Set from Telegram with /name", cancellationToken);
                await SendAsync(chatId, $"From now on my name is {wanted}.", cancellationToken);
            }

            return;
        }

        if (IsCommand(text, "/alerts"))
        {
            await SendAsync(chatId, await AlertsAsync(owner, AfterCommand(text, "/alerts").ToLowerInvariant(), cancellationToken), cancellationToken);
            return;
        }

        if (IsCommand(text, "/newschannel"))
        {
            await SendAsync(chatId, await NewsChannelAsync(owner, AfterCommand(text, "/newschannel").ToLowerInvariant(), cancellationToken), cancellationToken);
            return;
        }

        if (IsCommand(text, "/remember"))
        {
            string note = AfterCommand(text, "/remember");
            if (note.Length == 0)
            {
                await SendAsync(chatId, "Write it after the command, for example: /remember weekly NIFTY options expire on Tuesday.", cancellationToken);
                return;
            }

            // The note is for the agent this chat is talking with.
            string agent = AgentOf(chatId);
            await MemoryAsync(chatId, async memory =>
            {
                var saved = await memory.RememberAsync(agent, note, owner.ConsoleUser, "telegram", cancellationToken);
                return $"Saved as note M{saved.Id}. The {NameOf(agent)} reads it from the next question. /forget {saved.Id} takes it out.";
            }, cancellationToken);
            return;
        }

        if (IsCommand(text, "/forget"))
        {
            string arg = text["/forget".Length..].Trim().TrimStart('M', 'm');
            if (!long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
            {
                await SendAsync(chatId, "Which one? For example /forget 12. /memory lists them.", cancellationToken);
                return;
            }

            await MemoryAsync(chatId, async memory =>
            {
                var retired = await memory.UpdateAsync(id, null, AiMemoryStatus.Retired, owner.ConsoleUser, cancellationToken);
                return $"M{id} is retired: the {NameOf(retired.AgentKey)} no longer reads it. It can be restored on AI → Memory.";
            }, cancellationToken);
            return;
        }

        if (IsCommand(text, "/memory"))
        {
            await SendAsync(chatId, await MemoryListAsync(AgentOf(chatId), cancellationToken), cancellationToken);
            return;
        }

        await AskAsync(chatId, owner, AgentOf(chatId), text.Length <= 4000 ? text : text[..4000], spoken, cancellationToken);
    }

    /// <summary>
    /// A linked owner's voice note or audio file: refused politely past the limits, else downloaded, written down,
    /// shown as heard, and answered as typed text would be.
    /// </summary>
    private async Task VoiceAsync(JsonObject message, long chatId, long userId, TelegramOwner owner, TelegramAudio audio, CancellationToken cancellationToken)
    {
        var s = settings.CurrentValue.Voice;
        string? refusal =
            voice is null || !s.Enabled ? "Voice notes are switched off on this desk. Please type the question."
            : audio.Format is null ? "I can listen to voice notes, and to MP3, OGG or WAV audio. Please send it as a voice note, or type the question."
            // Amazon Transcribe is sent PCM, and the desk decodes Opus and WAV but not MP3.
            : audio.Format == "mp3" && s.UsesAmazonTranscribe ? "I cannot listen to MP3 audio at the moment. Please send it as a voice note, or as OGG or WAV audio, or type the question."
            : audio.Seconds > s.MaxSeconds ? $"That {audio.Kind} is {audio.Seconds} s long; I listen to {s.MaxSeconds} s at most. Please send a shorter one, or type the question."
            : audio.Bytes > s.MaxBytes ? TooBig(audio.Kind, s.MaxBytes)
            : null;
        if (refusal is not null)
        {
            await SendAsync(chatId, refusal, cancellationToken);
            return;
        }

        VoiceHeard heard;
        using (var typing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var typingLoop = TypingAsync(chatId, typing.Token);
            try
            {
                var (bytes, why) = await DownloadAsync(audio, s.MaxBytes, cancellationToken);
                heard = bytes is null ? VoiceHeard.Failed(why) : await voice!.HearAsync(bytes, audio, owner, chatId, cancellationToken);
            }
            finally
            {
                await typing.CancelAsync();
                try { await typingLoop; } catch (OperationCanceledException) { }
            }
        }

        if (heard.Text is null)
        {
            await SendAsync(chatId, heard.Error ?? $"I could not make out that {audio.Kind}.", cancellationToken);
            return;
        }

        // What was heard first, so a mishearing is seen before the answer it led to.
        await SendAsync(chatId, $"🎙 \"{(heard.Text.Length <= 3500 ? heard.Text : heard.Text[..3500] + "…")}\"", cancellationToken);
        string asTyped = VoiceText.AsTyped(heard.Text, AgentCommands.Select(c => c.Command), await VoiceNameAsync(cancellationToken));
        if (asTyped.Length == 0) return;
        await RespondAsync(message, chatId, userId, owner, asTyped, spoken: true, cancellationToken);
    }

    private static string TooBig(string kind, int maxBytes) =>
        $"That {kind} is larger than {maxBytes / (1024.0 * 1024.0):0.#} MB, the most I take. Please send a shorter one, or type the question.";

    /// <summary>
    /// The audio's bytes through the Bot API (getFile, then the file's URL), never more than
    /// <paramref name="maxBytes"/>; or why not. The URLs carry the bot's token, so neither is ever logged.
    /// </summary>
    private async Task<(byte[]? Bytes, string Why)> DownloadAsync(TelegramAudio audio, int maxBytes, CancellationToken cancellationToken)
    {
        const string Failed = "I could not download that from Telegram. Please send it again.";
        var client = http.CreateClient(HttpClientName);
        try
        {
            using var info = await client.GetAsync(
                $"https://api.telegram.org/bot{Token}/getFile?file_id={Uri.EscapeDataString(audio.FileId)}", cancellationToken);
            if (!info.IsSuccessStatusCode)
            {
                logger.LogInformation("Telegram assistant: getFile was refused (HTTP {Status})", (int)info.StatusCode);
                return (null, Failed);
            }

            var file = JsonNode.Parse(await info.Content.ReadAsStringAsync(cancellationToken))?["result"];
            string? path = file?["file_path"]?.GetValue<string>();
            if (string.IsNullOrEmpty(path)) return (null, Failed);
            if (file?["file_size"]?.GetValue<long>() > maxBytes) return (null, TooBig(audio.Kind, maxBytes));

            using var response = await client.GetAsync($"https://api.telegram.org/file/bot{Token}/{path}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Telegram assistant: a voice note's download was refused (HTTP {Status})", (int)response.StatusCode);
                return (null, Failed);
            }

            if (response.Content.Headers.ContentLength > maxBytes) return (null, TooBig(audio.Kind, maxBytes));
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var bytes = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                bytes.Write(buffer, 0, read);
                if (bytes.Length > maxBytes) return (null, TooBig(audio.Kind, maxBytes));
            }

            return (bytes.ToArray(), string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or FormatException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Telegram assistant: a voice note could not be downloaded ({Type})", ex.GetType().Name);
            return (null, Failed);
        }
    }

    /// <summary>The answer's spoken version as a voice message, and the one-time notice when Polly may not be asked.</summary>
    private async Task SpeakAsync(long chatId, TelegramOwner owner, string answer, CancellationToken cancellationToken)
    {
        if (voice is null) return;
        var spoken = await voice.SpeakAsync(answer, owner, chatId, cancellationToken);
        if (spoken.Mp3 is not null) await SendVoiceAsync(chatId, spoken.Mp3, cancellationToken);
        if (spoken.Notice is not null) await SendAsync(chatId, spoken.Notice, cancellationToken);
    }

    /// <summary>MP3 bytes as a Telegram voice message (sendVoice takes OGG/Opus, MP3 or M4A).</summary>
    private async Task SendVoiceAsync(long chatId, byte[] mp3, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id");
        var file = new ByteArrayContent(mp3);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
        form.Add(file, "voice", "reply.mp3");
        try
        {
            using var response = await http.CreateClient(HttpClientName).PostAsync($"https://api.telegram.org/bot{Token}/sendVoice", form, cancellationToken);
            if (!response.IsSuccessStatusCode) logger.LogInformation("Telegram assistant: a voice reply was refused (HTTP {Status})", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation("Telegram assistant: a voice reply failed ({Error})", ex.HttpRequestError);
        }
    }

    /// <summary>Whether the bot can send at all, for Ira's alerts (<see cref="IraAlertService"/>): the assistant is on and the bot has its token.</summary>
    public bool CanSend => settings.CurrentValue.TelegramAssistantEnabled && !string.IsNullOrWhiteSpace(Token);

    /// <summary>
    /// One of Ira's alerts as plain text to a linked owner's private chat. True when Telegram took it. Never throws for
    /// Telegram's trouble, and logs only at Information: an alert that did not go is not a desk incident.
    /// </summary>
    public async Task<bool> SendAlertTextAsync(long chatId, string text, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.CreateClient(HttpClientName).PostAsJsonAsync($"https://api.telegram.org/bot{Token}/sendMessage",
                new JsonObject { ["chat_id"] = chatId, ["text"] = text, ["disable_web_page_preview"] = true }, cancellationToken);
            if (response.IsSuccessStatusCode) return true;
            logger.LogInformation("Telegram assistant: an alert was refused (HTTP {Status})", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Telegram assistant: an alert could not be sent ({Type})", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>An alert's spoken words (MP3) as a voice message after its text; as quiet as <see cref="SendAlertTextAsync"/>.</summary>
    public async Task<bool> SendAlertVoiceAsync(long chatId, byte[] mp3, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id");
        var file = new ByteArrayContent(mp3);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
        form.Add(file, "voice", "alert.mp3");
        try
        {
            using var response = await http.CreateClient(HttpClientName).PostAsync($"https://api.telegram.org/bot{Token}/sendVoice", form, cancellationToken);
            if (response.IsSuccessStatusCode) return true;
            logger.LogInformation("Telegram assistant: an alert's voice note was refused (HTTP {Status})", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Telegram assistant: an alert's voice note could not be sent ({Type})", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>The agent a chat is talking with: the one its last question went to, while the conversation lasts; else the Desk Assistant.</summary>
    private string AgentOf(long chatId) =>
        _history.TryGetValue(chatId, out var h) && _time.GetUtcNow().UtcDateTime - h.LastUtc < HistoryIdle ? h.Agent : AiCatalog.DeskAssistant;

    /// <summary>What the bot calls an agent: "Assistant", "AI Trader".</summary>
    public static string NameOf(string agentKey) =>
        AgentCommands.FirstOrDefault(c => c.Agent == agentKey).Name ?? AiCatalog.AgentName(agentKey);

    /// <summary>
    /// What the owner calls the voice assistant, from the assistant's one voice (<see cref="AiVoiceService.NameAsync"/>),
    /// which the console hears with too; <c>Ai:Voice:Name</c> on a desk without a voice.
    /// </summary>
    private Task<string> VoiceNameAsync(CancellationToken cancellationToken) =>
        voice is null ? Task.FromResult(settings.CurrentValue.Voice.Name) : voice.Voice.NameAsync(cancellationToken);

    /// <summary>
    /// <c>/alerts on</c>, <c>/alerts off</c> or <c>/alerts</c>: the owner's own switch for Ira's alerts and briefings
    /// (<see cref="IraAlertPrefs"/>), and where it stands, with a word when the desk-wide switch is off.
    /// </summary>
    private async Task<string> AlertsAsync(TelegramOwner owner, string argument, CancellationToken cancellationToken)
    {
        var s = settings.CurrentValue.Voice.Alerts;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        bool on;
        switch (argument)
        {
            case "on" or "off":
                on = argument == "on";
                await IraAlertPrefs.SetAsync(db, owner.TelegramUserId, on, owner.ConsoleUser, _time.GetUtcNow().UtcDateTime, cancellationToken);
                logger.LogInformation("Telegram assistant: {User} turned Ira's alerts {State}", owner.ConsoleUser, argument);
                break;
            case "":
                on = await IraAlertPrefs.IsOnAsync(db, owner.TelegramUserId, cancellationToken);
                break;
            default:
                return IraAlertText.AlertsUsage;
        }

        string said = on ? IraAlertText.AlertsOn(s) : IraAlertText.AlertsOff;
        return on && !s.Enabled ? said + IraAlertText.DeskOff : said;
    }

    /// <summary>The words posted in a channel when it becomes the news channel: the test that the bot may post there.</summary>
    public const string NewsChannelHello =
        "Yahan OpenFNO ke news alerts aayenge: badi khabar, Indian market pe uska asar, aur NIFTY ka haal. Hinglish mein, text aur awaaz.";

    /// <summary>What the bot says to a channel post forwarded to it: the channel's id, and the command that sends the news there.</summary>
    public static string NewsChannelFound(long id, string? title) =>
        $"Yeh channel{(string.IsNullOrWhiteSpace(title) ? string.Empty : $" \"{title.Trim()}\"")} hai, ID {id.ToString(CultureInfo.InvariantCulture)}. " +
        $"News alerts yahan bhejne ke liye likho: /newschannel {id.ToString(CultureInfo.InvariantCulture)} (pehle is bot ko channel ka admin banao, post karne ki ijaazat ke saath).";

    /// <summary>
    /// <c>/newschannel &lt;id&gt;</c>, <c>/newschannel off</c> or <c>/newschannel</c>: where the big-news alerts go
    /// (<see cref="IraNewsChannel"/>). A channel is set only after the bot has posted in it, so a channel it cannot post
    /// to is never chosen.
    /// </summary>
    private async Task<string> NewsChannelAsync(TelegramOwner owner, string argument, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var now = _time.GetUtcNow().UtcDateTime;
        switch (argument)
        {
            case "":
                return await IraNewsChannel.ReadAsync(db, cancellationToken) is long current
                    ? $"News alerts abhi channel {current.ToString(CultureInfo.InvariantCulture)} mein jaate hain, text aur awaaz. /newschannel off se wapas aapke chat mein."
                    : "News alerts abhi aapke is chat mein aate hain. Channel mein bhejne ke liye: bot ko channel ka admin banao, channel ki koi post mujhe forward karo, phir jo command main bataun woh bhejo.";
            case "off":
                await IraNewsChannel.SetAsync(db, null, owner.ConsoleUser, now, cancellationToken);
                logger.LogInformation("Telegram assistant: {User} sent the news alerts back to the owners' chats", owner.ConsoleUser);
                return "Theek hai: news alerts ab aapke is chat mein aayenge.";
        }

        if (!long.TryParse(argument, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long channel) || channel >= 0)
        {
            return "Channel ka ID minus se shuru hota hai, jaise /newschannel -1001234567890. Channel ki koi post mujhe forward karo, main ID bata dunga.";
        }

        if (!await SendAlertTextAsync(channel, NewsChannelHello, cancellationToken))
        {
            return $"Main channel {channel.ToString(CultureInfo.InvariantCulture)} mein post nahi kar paaya. Bot ko channel ka admin banao, post karne ki ijaazat ke saath, phir dobara bhejo.";
        }

        await IraNewsChannel.SetAsync(db, channel, owner.ConsoleUser, now, cancellationToken);
        logger.LogInformation("Telegram assistant: {User} set the news channel to {Channel}", owner.ConsoleUser, channel);
        return "Ho gaya: ab se badi khabar ke alerts us channel mein jaayenge, text aur awaaz, din ho ya raat. /newschannel off se wapas aapke chat mein.";
    }

    /// <summary>
    /// The channel a forwarded post came from: Bot API 7's <c>forward_origin</c> of type channel, or the older
    /// <c>forward_from_chat</c>; null for anything else.
    /// </summary>
    public static (long Id, string? Title)? ForwardedChannel(JsonObject message)
    {
        JsonNode? chat = message["forward_origin"] is JsonObject origin && origin["type"]?.GetValue<string>() == "channel"
            ? origin["chat"]
            : message["forward_from_chat"];
        if (chat is not JsonObject c || c["type"]?.GetValue<string>() != "channel") return null;
        return c["id"] is JsonValue v && v.TryGetValue(out long id) ? (id, c["title"]?.GetValue<string>()) : null;
    }

    /// <summary>
    /// Whether the message was forwarded from someone else: Bot API 7's <c>forward_origin</c>, or the older
    /// <c>forward_from</c>, <c>forward_from_chat</c>, <c>forward_sender_name</c> and <c>forward_date</c>.
    /// </summary>
    public static bool IsForwarded(JsonObject message) =>
        message["forward_origin"] is not null || message["forward_from"] is not null || message["forward_from_chat"] is not null
        || message["forward_sender_name"] is not null || message["forward_date"] is not null;

    /// <summary>What the bot says to a forwarded command or PIN, which it does not run.</summary>
    public const string ForwardedCommandText =
        "That is a forwarded message, so I do not run the command or PIN in it: someone else wrote it. Type it yourself if you mean it.";

    /// <summary>What follows a command: "/trader why?" and "/trader@bot why?" both give "why?".</summary>
    private static string AfterCommand(string text, string command)
    {
        string rest = text[command.Length..];
        if (rest.StartsWith('@'))
        {
            int space = rest.IndexOf(' ');
            rest = space < 0 ? string.Empty : rest[space..];
        }

        return rest.Trim();
    }

    /// <param name="spoken">The question came as a voice note: its prompt gets <see cref="VoiceText.PromptNote"/>, and the answer is spoken too.</param>
    private async Task AskAsync(long chatId, TelegramOwner owner, string agentKey, string question, bool spoken, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        // A conversation is with one agent: another agent starts its own.
        var turns = _history.TryGetValue(chatId, out var h) && now - h.LastUtc < HistoryIdle && h.Agent == agentKey ? h.Turns : [];
        var messages = turns.TakeLast(HistoryMessages).Append(new AiMessage("user", question)).ToList();
        _history[chatId] = (agentKey, turns, now);

        using var typing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var typingLoop = TypingAsync(chatId, typing.Token);
        AiAskResult result;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            long? consoleUserId = await db.AppUsers.AsNoTracking().Where(u => u.UserName == owner.ConsoleUser).Select(u => (long?)u.Id).FirstOrDefaultAsync(cancellationToken);
            var gateway = scope.ServiceProvider.GetRequiredService<AiGateway>();
            result = await gateway.AskAsync(new AiAskInput(
                agentKey, null, messages, null, 4096, 0.2, $"tg-{chatId}", "telegram", owner.ConsoleUser, consoleUserId,
                PromptNote: spoken ? VoiceText.PromptNote(await VoiceNameAsync(cancellationToken)) : null),
                NullAiStreamSink.Instance, cancellationToken);
        }
        finally
        {
            await typing.CancelAsync();
            try { await typingLoop; } catch (OperationCanceledException) { }
        }

        if (result.Outcome != AiCallOutcome.Ok)
        {
            string why = result.RefusalStatus is null ? $"No model answered (call #{result.CallId}): {result.Error}" : result.Error;
            // An action this call proposed was never shown: it is cancelled, and the owner told that nothing waits.
            string? withdrawn = await WithdrawUnshownAsync(chatId, result.CallId, "the answer that proposed it failed before its PIN request was sent.", cancellationToken);
            await SendAsync(chatId, withdrawn is null ? why : why + "\n\n" + withdrawn, cancellationToken);
            return;
        }

        _history[chatId] = (agentKey, messages.Append(new AiMessage("assistant", result.Text)).TakeLast(HistoryMessages).ToList(), _time.GetUtcNow().UtcDateTime);
        // Another agent than the Assistant is named, so the owner knows who answered.
        string who = agentKey == AiCatalog.DeskAssistant ? string.Empty : $"{NameOf(agentKey)} · ";
        string footer = $"— {who}{ShortModel(result.Model)} · {result.Seconds:0} s" +
            (result.Tools.Count > 0 ? $" · {result.Tools.Count} tool call{(result.Tools.Count == 1 ? "" : "s")}" : string.Empty) +
            (result.MemoryIds.Count > 0 ? $" · read {result.MemoryIds.Count} memor{(result.MemoryIds.Count == 1 ? "y" : "ies")}" : string.Empty) +
            $" · call #{result.CallId}";
        var parts = TelegramText.Split(result.Text.Trim() + "\n\n" + footer);
        for (int i = 0; i < parts.Count; i++)
        {
            // The verdict buttons go under the last part of the answer.
            await SendAsync(chatId, parts[i], cancellationToken, html: true, markup: i == parts.Count - 1 ? VerdictButtons(result.CallId) : null);
        }

        await OfferConfirmAsync(chatId, result, cancellationToken);
        if (spoken) await SpeakAsync(chatId, owner, result.Text, cancellationToken);
    }

    /// <summary>
    /// After an answer whose model proposed an action: the summary code wrote, when it expires, and "Type your PIN to
    /// confirm, or /cancel", with a line first when it replaced an older action. The model's own words are not what the
    /// owner confirms. Only once Telegram has taken this message can a typed PIN confirm the action; one stored by a
    /// proposal tool that then failed, or whose message was refused, is cancelled instead.
    /// </summary>
    private async Task OfferConfirmAsync(long chatId, AiAskResult result, CancellationToken cancellationToken)
    {
        if (!result.Tools.Any(t => AiToolNames.Actions.Contains(t.Name))) return;
        string? withdrawn;
        if (!result.Tools.Any(t => t.Ok && AiToolNames.Actions.Contains(t.Name)))
        {
            // A proposal tool failed after storing its action: the answer does not stand behind it.
            withdrawn = await WithdrawUnshownAsync(chatId, result.CallId, "its proposal did not finish, so it was not offered.", cancellationToken);
        }
        else
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IraActions>() is not { } actions) return;
            if (await actions.ProposedByAsync(result.CallId, cancellationToken) is not { } action) return;
            var replaced = await actions.ReplacedAsync(result.CallId, ActionConversation(chatId), cancellationToken);
            string ask = (replaced.Count > 0 ? IraActionText.Replaces(replaced) + "\n" : string.Empty) + IraActionText.AskPin(action);
            if (await SendAsync(chatId, ask, cancellationToken) is not null)
            {
                _offered[chatId] = action.Id;
                return;
            }

            withdrawn = await WithdrawUnshownAsync(chatId, result.CallId, "Telegram refused its PIN request.", cancellationToken);
        }

        if (withdrawn is not null) await SendAsync(chatId, withdrawn, cancellationToken);
    }

    /// <summary>
    /// Cancels what model call <paramref name="callId"/> proposed in this chat and the owner was never shown
    /// (<see cref="IraActions.WithdrawProposedByAsync"/>), and says so: the line for the owner, or null when it proposed
    /// nothing that still waited.
    /// </summary>
    private async Task<string?> WithdrawUnshownAsync(long chatId, long callId, string why, CancellationToken cancellationToken)
    {
        if (callId <= 0) return null;
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IraActions>() is not { } actions) return null;
        var (withdrawn, replaced) = await actions.WithdrawProposedByAsync(callId, ActionConversation(chatId), why, cancellationToken);
        return withdrawn.Count == 0 ? null : IraActionText.Withdrawn(withdrawn, replaced);
    }

    private static JsonObject VerdictButtons(long callId) => Keyboard(("👍", $"fb:1:{callId}"), ("👎", $"fb:-1:{callId}"));

    private static JsonObject Keyboard(params (string Text, string Data)[] buttons) => new()
    {
        ["inline_keyboard"] = new JsonArray(new JsonArray(buttons.Select(b => (JsonNode)new JsonObject { ["text"] = b.Text, ["callback_data"] = b.Data }).ToArray())),
    };

    private static bool IsCommand(string text, string command) =>
        text.Equals(command, StringComparison.OrdinalIgnoreCase)
        || text.StartsWith(command + " ", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith(command + "@", StringComparison.OrdinalIgnoreCase);

    /// <summary>A button under a message. Public for tests.</summary>
    public async Task HandleButtonAsync(JsonObject press, CancellationToken cancellationToken)
    {
        string pressId = press["id"]?.GetValue<string>() ?? string.Empty;
        long userId = press["from"]?["id"]?.GetValue<long>() ?? 0;
        string data = press["data"]?.GetValue<string>() ?? string.Empty;
        long chatId = press["message"]?["chat"]?["id"]?.GetValue<long>() ?? 0;
        long messageId = press["message"]?["message_id"]?.GetValue<long>() ?? 0;

        var owner = (await OwnersAsync(cancellationToken)).FirstOrDefault(o => o.TelegramUserId == userId);
        if (owner is null || chatId == 0)
        {
            await CallApiAsync("answerCallbackQuery", new JsonObject { ["callback_query_id"] = pressId }, cancellationToken);
            return;
        }

        string[] f = data.Split(':');
        string toast;
        JsonObject? markup = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var memory = scope.ServiceProvider.GetRequiredService<AiMemoryService>();
            switch (f)
            {
                case ["fb", var sc, var idText] when int.TryParse(sc, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int score)
                    && long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long callId):
                    var (answered, _) = await memory.FeedbackAsync(callId, score, null, owner.ConsoleUser, "telegram", cancellationToken);
                    toast = score == 1 ? "Noted: a good answer." : "Noted: a bad answer.";
                    markup = Keyboard((score == 1 ? "👍 noted" : "👎 noted", "noop"));
                    if (score == -1)
                    {
                        long? prompt = await SendAsync(chatId,
                            $"What should it have said? Reply to this message with the right answer or rule (call #{callId}). It becomes a correction the {NameOf(answered.AgentKey)} reads from the next question.",
                            cancellationToken, markup: new JsonObject { ["force_reply"] = true, ["input_field_placeholder"] = "The right answer or rule" });
                        if (prompt is long promptId) _corrections[promptId] = (callId, _time.GetUtcNow().UtcDateTime);
                    }

                    break;
                case ["mem", var verb, var idText] when verb is "a" or "r"
                    && long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long memoryId):
                    var saved = await memory.UpdateAsync(memoryId, null, verb == "a" ? AiMemoryStatus.Active : AiMemoryStatus.Rejected, owner.ConsoleUser, cancellationToken);
                    toast = verb == "a" ? $"M{saved.Id} approved: the {NameOf(saved.AgentKey)} reads it from now on." : $"M{saved.Id} rejected.";
                    markup = Keyboard((verb == "a" ? $"Approved by {owner.ConsoleUser}" : $"Rejected by {owner.ConsoleUser}", "noop"));
                    break;
                default:
                    toast = string.Empty;
                    break;
            }
        }
        catch (AiMemoryException ex)
        {
            toast = ex.Message;
        }

        await CallApiAsync("answerCallbackQuery", new JsonObject { ["callback_query_id"] = pressId, ["text"] = toast.Length > 190 ? toast[..190] : toast }, cancellationToken);
        if (markup is not null && messageId > 0)
        {
            await CallApiAsync("editMessageReplyMarkup", new JsonObject { ["chat_id"] = chatId, ["message_id"] = messageId, ["reply_markup"] = markup }, cancellationToken);
        }
    }

    /// <summary>
    /// The day's lessons in one message to every linked owner: each was tested by the check before it was
    /// used, so nothing waits for an answer (owner, 1 Oct). /forget takes one out.
    /// </summary>
    public async Task LessonsProposedAsync(IReadOnlyList<AiMemory> lessons, CancellationToken cancellationToken)
    {
        if (!Enabled || lessons.Count == 0) return;
        var used = lessons.Where(l => l.Status == AiMemoryStatus.Active).ToList();
        var dropped = lessons.Where(l => l.Status != AiMemoryStatus.Active).ToList();
        var text = new System.Text.StringBuilder();
        text.Append($"Today's check tested {lessons.Count} lesson{(lessons.Count == 1 ? "" : "s")} for the {AiCatalog.AgentName(lessons[0].AgentKey)}.");
        if (used.Count > 0)
        {
            text.Append("\n\nLearned (fixed the question it came from, broke nothing):");
            foreach (var l in used) text.Append($"\nM{l.Id}: {l.Text}");
        }

        if (dropped.Count > 0)
        {
            text.Append("\n\nDropped:");
            foreach (var l in dropped) text.Append($"\nM{l.Id}: {l.DecidedBy.Replace("check: ", string.Empty)}");
        }

        text.Append("\n\nNothing to answer. /forget N takes a lesson out; all of it is on Today and AI → Memory.");
        foreach (var owner in await OwnersAsync(cancellationToken))
        {
            await SendAsync(owner.TelegramUserId, text.ToString(), cancellationToken);
        }
    }

    private async Task MemoryAsync(long chatId, Func<AiMemoryService, Task<string>> action, CancellationToken cancellationToken)
    {
        string reply;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            reply = await action(scope.ServiceProvider.GetRequiredService<AiMemoryService>());
        }
        catch (AiMemoryException ex)
        {
            reply = ex.Message;
        }

        await SendAsync(chatId, reply, cancellationToken);
    }

    private async Task<string> MemoryListAsync(string agentKey, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var rows = await db.AiMemories.AsNoTracking()
            .Where(m => m.AgentKey == agentKey && (m.Status == AiMemoryStatus.Active || m.Status == AiMemoryStatus.Proposed))
            .OrderByDescending(m => m.Id)
            .ToListAsync(cancellationToken);
        var active = rows.Where(m => m.Status == AiMemoryStatus.Active).ToList();
        int waiting = rows.Count - active.Count;
        string name = NameOf(agentKey);
        if (active.Count == 0 && waiting == 0) return $"The {name} has no memories yet. Teach it with /remember, or 👎 an answer and reply with what it should have said.";

        var lines = active.Take(15).Select(m => $"M{m.Id} ({m.Kind}): {(m.Text.Length <= 160 ? m.Text : m.Text[..159] + "…")}").ToList();
        if (active.Count > 15) lines.Add($"…and {active.Count - 15} more on AI → Memory.");
        if (waiting > 0) lines.Add($"{waiting} lesson{(waiting == 1 ? "" : "s")} waiting for your approval on AI → Memory.");
        return $"The {name} reads {active.Count} memor{(active.Count == 1 ? "y" : "ies")}:\n" + string.Join("\n", lines) + "\n/forget N takes one out.";
    }

    private async Task CallApiAsync(string method, JsonObject body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.CreateClient(HttpClientName).PostAsJsonAsync($"https://api.telegram.org/bot{Token}/{method}", body, cancellationToken);
            if (!response.IsSuccessStatusCode) logger.LogInformation("Telegram assistant: {Method} was refused (HTTP {Status})", method, (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation("Telegram assistant: {Method} failed ({Error})", method, ex.HttpRequestError);
        }
    }

    private async Task TypingAsync(long chatId, CancellationToken cancellationToken)
    {
        var client = http.CreateClient(HttpClientName);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var _ = await client.PostAsJsonAsync($"https://api.telegram.org/bot{Token}/sendChatAction",
                    new { chat_id = chatId, action = "typing" }, cancellationToken);
            }
            catch (HttpRequestException)
            {
                // Only a courtesy.
            }

            await Task.Delay(TimeSpan.FromSeconds(4), _time, cancellationToken);
        }
    }

    /// <summary>
    /// Sends one message, with buttons or a reply prompt when given; as HTML
    /// when asked, and as plain text if Telegram refuses the HTML. The sent
    /// message's id, or null when it was not sent.
    /// </summary>
    private async Task<long?> SendAsync(long chatId, string text, CancellationToken cancellationToken, bool html = false, JsonObject? markup = null)
    {
        var client = http.CreateClient(HttpClientName);
        if (html)
        {
            var rich = new JsonObject { ["chat_id"] = chatId, ["text"] = TelegramText.ToHtml(text), ["parse_mode"] = "HTML", ["disable_web_page_preview"] = true };
            if (markup is not null) rich["reply_markup"] = markup.DeepClone();
            using var sent = await client.PostAsJsonAsync($"https://api.telegram.org/bot{Token}/sendMessage", rich, cancellationToken);
            if (sent.IsSuccessStatusCode) return await MessageIdAsync(sent, cancellationToken);
        }

        var plain = new JsonObject { ["chat_id"] = chatId, ["text"] = text, ["disable_web_page_preview"] = true };
        if (markup is not null) plain["reply_markup"] = markup.DeepClone();
        using var response = await client.PostAsJsonAsync($"https://api.telegram.org/bot{Token}/sendMessage", plain, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Telegram assistant: a reply was refused (HTTP {Status})", (int)response.StatusCode);
            return null;
        }

        return await MessageIdAsync(response, cancellationToken);
    }

    private static async Task<long?> MessageIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?["result"]?["message_id"]?.GetValue<long>();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<TelegramOwner>> OwnersAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var rows = await db.SystemSettings.AsNoTracking().Where(s => s.Key.StartsWith(OwnerPrefix)).ToListAsync(cancellationToken);
        // Only links of an active admin count (24 Nov 2026). A link outlived its account being disabled, demoted or
        // deleted, and kept getting desk-wide answers and alerts; revoking an account's sessions now deletes its
        // links as well (UserAdminService), and this check covers a row left from before that.
        var admins = (await db.AppUsers.AsNoTracking()
                .Where(u => u.IsActive && u.Role == UserRoles.Admin)
                .Select(u => u.UserName)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        return rows
            .Where(r => admins.Contains(r.Value))
            .Select(r => long.TryParse(r.Key[OwnerPrefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long id)
                ? new TelegramOwner(id, r.Value, r.Reason ?? string.Empty, DateTime.SpecifyKind(r.UpdatedUtc, DateTimeKind.Utc))
                : null)
            .Where(o => o is not null)
            .Select(o => o!)
            .ToList();
    }

    private async Task LinkAsync(long telegramUserId, string consoleUser, string telegramName, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        string key = OwnerPrefix + telegramUserId.ToString(CultureInfo.InvariantCulture);
        var now = _time.GetUtcNow().UtcDateTime;
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (row is null)
        {
            row = new SystemSetting { Key = key, CreatedUtc = now };
            db.SystemSettings.Add(row);
        }

        row.Value = consoleUser;
        row.UpdatedBy = consoleUser;
        row.Reason = telegramName;
        row.UpdatedUtc = now;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Telegram assistant: {Telegram} linked to {User}", telegramName, consoleUser);
    }

    public async Task<bool> UnlinkAsync(long telegramUserId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        string key = OwnerPrefix + telegramUserId.ToString(CultureInfo.InvariantCulture);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (row is null) return false;
        db.SystemSettings.Remove(row);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<long> ReadOffsetAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        string? value = await db.SystemSettings.AsNoTracking().Where(s => s.Key == OffsetKey).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long offset) ? offset : 0;
    }

    private async Task SaveOffsetAsync(long offset, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == OffsetKey, cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;
        if (row is null)
        {
            row = new SystemSetting { Key = OffsetKey, CreatedUtc = now };
            db.SystemSettings.Add(row);
        }

        row.Value = offset.ToString(CultureInfo.InvariantCulture);
        row.UpdatedUtc = now;
        row.UpdatedBy = "telegram-assistant";
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string ShortModel(string id) => id.Contains('/') ? id[(id.IndexOf('/') + 1)..] : id;
}
