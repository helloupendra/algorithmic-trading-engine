using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Ai;

/// <summary>A memory put into a call's system prompt, with its similarity to the question when the memories had to be ranked.</summary>
public sealed record AiRecalled(long Id, string Kind, string Text, string Context, double? Score);

/// <summary>
/// Reads an agent's memories into its system prompt: all of them while they
/// fit, the ones closest to the question once they do not.
/// </summary>
/// <remarks>
/// <para>
/// Only <see cref="AiMemoryStatus.Active"/> memories are read, and only for an
/// agent that has memory (<see cref="AiSettings.MemoryAgents"/>). While they
/// fit <see cref="AiSettings.MemoryBudgetChars"/> and
/// <see cref="AiSettings.MemoryMaxItems"/>, every one is sent and nothing is
/// embedded. Past that the question is embedded and the memories are ranked
/// by cosine similarity, and those below <see cref="AiSettings.MemoryMinScoreFor"/>
/// stay out. When no embedding model answers, they are ranked by the words
/// they share with the question (<see cref="AiWordSearch"/>), and the newest
/// fill what is left: memory must never stop an answer.
/// </para>
/// <para>
/// The memories are told to the model as guidance, not data: a number still
/// comes from the tools, and a note that disagrees with a tool is out of date.
/// Every embedding call is a row on the Calls tab (agent <c>memory</c>).
/// </para>
/// </remarks>
public sealed class AiMemoryBook(
    TradingDbContext db,
    NvidiaChatClient client,
    IOptionsMonitor<AiSettings> settings,
    ILogger? logger = null,
    TimeProvider? time = null,
    AiEmbedder? embedder = null)
{
    /// <summary>The active embedding model's door (<see cref="AiEmbedder"/>); NVIDIA's alone when none is given.</summary>
    private readonly AiEmbedder _embedder = embedder ?? new AiEmbedder(client, settings);

    /// <summary>The longest memory text; a longer one is refused, not cut.</summary>
    public const int MaxText = 600;

    /// <summary>The longest question kept as a memory's context.</summary>
    public const int MaxContext = 400;

    /// <summary>What one memory costs in the prompt beyond its text: its id, kind and quotes.</summary>
    private const int Overhead = 24;

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public const string Preamble =
        "Memory: notes kept for you from earlier work. The owner wrote or approved each one. They are guidance, not " +
        "data: still read the tools for every number, and if a note disagrees with what a tool shows now, trust the " +
        "tool and say the note may be out of date.";

    /// <summary>
    /// The active memories <paramref name="agentKey"/> carries into this call,
    /// each counted as used. The counts, and any embedding call's audit row,
    /// are saved with the caller's next <c>SaveChanges</c>.
    /// </summary>
    /// <param name="trial">Memories read on this call whatever their status: a lesson tested before it is used.</param>
    /// <param name="count">False for a rehearsal (<see cref="AiAskInput.CountMemoryUses"/>): read, not counted as used.</param>
    public async Task<IReadOnlyList<AiRecalled>> RecallAsync(
        string agentKey, string question, CancellationToken cancellationToken, IReadOnlyList<long>? trial = null, bool count = true)
    {
        var s = settings.CurrentValue;
        if (!s.HasMemory(agentKey)) return [];

        var tried = trial ?? [];
        var active = await db.AiMemories
            .Where(m => m.AgentKey == agentKey && (m.Status == AiMemoryStatus.Active || tried.Contains(m.Id)))
            .ToListAsync(cancellationToken);
        if (string.Equals(agentKey, AiCatalog.AiTrader, StringComparison.OrdinalIgnoreCase))
        {
            active = await LearnedBeforeTodayAsync(active, tried, cancellationToken);
        }

        if (active.Count == 0) return [];

        var ordered = active
            .OrderBy(m => KindOrder(m.Kind))
            .ThenByDescending(m => m.ActivatedUtc ?? m.CreatedUtc)
            .ThenByDescending(m => m.Id)
            .ToList();

        IReadOnlyList<(AiMemory Memory, double? Score)> ranked =
            active.Sum(Size) <= s.MemoryBudgetChars && active.Count <= s.MemoryMaxItems
                ? ordered.Select(m => (m, (double?)null)).ToList()
                : await RankAsync(agentKey, ordered, question, s, cancellationToken);

        var picked = new List<(AiMemory Memory, double? Score)>();
        int chars = 0;
        foreach (var (memory, score) in ranked)
        {
            if (picked.Count >= s.MemoryMaxItems) break;
            int size = Size(memory);
            if (chars + size > s.MemoryBudgetChars) continue;
            picked.Add((memory, score));
            chars += size;
        }

        // A counter, not a ledger: two answers at the same moment may count one use. A rehearsal reads, never counts.
        if (count)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            foreach (var (memory, _) in picked)
            {
                memory.Uses++;
                memory.LastUsedUtc = now;
            }
        }

        return picked.Select(p => new AiRecalled(p.Memory.Id, p.Memory.Kind, p.Memory.Text, p.Memory.Context,
            p.Score is double sc ? Math.Round(sc, 4) : null)).ToList();
    }

    /// <summary>
    /// The AI Trader's memories as its next look reads them (<c>AiTraderMemory</c>): a lesson only once the day it was
    /// learned from (its reflection's day) is over, so the owner's chat with it is given what its decisions are, never
    /// a lesson reflected from today's own session. Notes and corrections, and a lesson on trial, as they are. Its
    /// decisions never come here: they send their own prompt, bounded by the moment each decides at.
    /// </summary>
    private async Task<List<AiMemory>> LearnedBeforeTodayAsync(List<AiMemory> memories, IReadOnlyList<long> tried, CancellationToken cancellationToken)
    {
        var reportIds = memories.Where(m => m.Kind == AiMemoryKind.Lesson && m.SourceReportId != null).Select(m => m.SourceReportId!.Value).Distinct().ToList();
        var days = reportIds.Count == 0
            ? []
            : await db.AiReports.AsNoTracking()
                .Where(r => reportIds.Contains(r.Id) && r.SessionDate != null)
                .ToDictionaryAsync(r => r.Id, r => r.SessionDate!.Value, cancellationToken);
        var today = IstTime.DateOf(_time.GetUtcNow().UtcDateTime);
        return memories
            .Where(m => m.Kind != AiMemoryKind.Lesson || tried.Contains(m.Id)
                        || (m.SourceReportId is long r && days.TryGetValue(r, out var learned) && learned < today))
            .ToList();
    }

    /// <summary>The system prompt's memory section for <paramref name="recalled"/>.</summary>
    public static string Block(IReadOnlyList<AiRecalled> recalled)
    {
        var text = new StringBuilder(Preamble);
        foreach (var r in recalled)
        {
            text.Append("\n[M").Append(r.Id).Append("] ").Append(r.Kind);
            if (r.Context.Length > 0) text.Append(" (asked: \"").Append(r.Context).Append("\")");
            text.Append(": ").Append(r.Text);
        }

        return text.ToString();
    }

    /// <summary>Whether <paramref name="memory"/>'s vector is missing, or is another model's than the active one.</summary>
    public async Task<bool> NeedsEmbeddingAsync(AiMemory memory, CancellationToken cancellationToken) =>
        memory.EmbeddingModel != await _embedder.ActiveModelAsync(db, cancellationToken);

    /// <summary>
    /// Embeds <paramref name="memory"/>'s text as it stands, with an audit row.
    /// A failure leaves it without a vector; it is embedded again when it is
    /// first ranked. Saved with the caller's next <c>SaveChanges</c>.
    /// </summary>
    public async Task EmbedAsync(AiMemory memory, CancellationToken cancellationToken)
    {
        string model = await _embedder.ActiveModelAsync(db, cancellationToken);
        if (!_embedder.CanEmbed(model)) return;
        var clock = Stopwatch.StartNew();
        try
        {
            // A memory the provider's screening refuses keeps the model's name with no vector: it is sent unranked and
            // not sent to be embedded again until its text changes.
            var (vectors, tokens, refused) = await _embedder.EmbedSkippingRefusedAsync(model, [EmbedText(memory)], "passage", cancellationToken);
            memory.Embedding = vectors[0];
            memory.EmbeddingModel = model;
            Audit(memory.AgentKey, model, refused > 0
                ? $"The provider's content screening refused memory M{(memory.Id > 0 ? memory.Id : 0)} for {memory.AgentKey}; it is sent unranked."
                : $"Embedded memory M{(memory.Id > 0 ? memory.Id : 0)} for {memory.AgentKey}.", null, tokens, clock);
        }
        catch (AiAttemptFailedException ex)
        {
            memory.Embedding = [];
            memory.EmbeddingModel = string.Empty;
            Audit(memory.AgentKey, model, $"Could not embed a memory for {memory.AgentKey}.", ex.Outcome, null, clock);
            _logger.LogInformation("Agent memory: a memory could not be embedded ({Error}); it is embedded when it is first ranked", ex.Outcome);
        }
    }

    private async Task<IReadOnlyList<(AiMemory Memory, double? Score)>> RankAsync(
        string agentKey, List<AiMemory> ordered, string question, AiSettings s, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(question)) return ordered.Select(m => (m, (double?)null)).ToList();
        string model = await _embedder.ActiveModelAsync(db, cancellationToken);
        if (!_embedder.CanEmbed(model) || _embedder.Resting) return ByWords(ordered, question);

        // Only the active model's vectors are compared: another model's is made again first. A memory with the active
        // model's name and no vector is one its screening refused: it is not sent again, and goes unranked.
        var clock = Stopwatch.StartNew();
        var missing = ordered.Where(m => m.EmbeddingModel != model).ToList();
        int? tokens = 0;
        try
        {
            if (missing.Count > 0)
            {
                var (vectors, used, _) = await _embedder.EmbedSkippingRefusedAsync(model, missing.Select(EmbedText).ToList(), "passage", cancellationToken);
                for (int i = 0; i < missing.Count; i++)
                {
                    missing[i].Embedding = vectors[i];
                    missing[i].EmbeddingModel = model;
                }

                tokens += used ?? 0;
            }

            var (query, queryTokens) = await _embedder.EmbedAsync(model, [Cut(question, 2000)], "query", cancellationToken);
            tokens += queryTokens ?? 0;
            var q = AiDocIndex.Unit(query[0]);

            var ranked = ordered
                .Where(m => m.Embedding.Length > 0)
                .Select(m => (Memory: m, Score: Dot(q, AiDocIndex.Unit(m.Embedding))))
                .Where(x => x.Score >= s.MemoryMinScoreFor(model))
                .OrderByDescending(x => x.Score)
                .Select(x => (x.Memory, (double?)x.Score))
                .Concat(ordered.Where(m => m.Embedding.Length == 0).Select(m => (m, (double?)null)))
                .ToList();
            Audit(agentKey, model, $"Ranked {ordered.Count} memories for a {agentKey} question; {ranked.Count(x => x.Item2 is not null)} close enough" +
                (missing.Count > 0 ? $"; embedded {missing.Count}." : "."), null, tokens, clock);
            return ranked;
        }
        catch (AiAttemptFailedException ex)
        {
            Audit(agentKey, model, $"Could not rank {ordered.Count} memories for a {agentKey} question by meaning; ranked them by words.", ex.Outcome, null, clock);
            _logger.LogInformation("Agent memory: ranking by meaning failed ({Error}); the memories are ranked by words", ex.Outcome);
            return ByWords(ordered, question);
        }
    }

    /// <summary>The memories sharing words with the question, best first, then the others in their order. No score: it is not a similarity.</summary>
    private static IReadOnlyList<(AiMemory Memory, double? Score)> ByWords(List<AiMemory> ordered, string question)
    {
        var found = new AiWordSearch(ordered.Select(EmbedText).ToList()).Search(question).Select(f => ordered[f.Index]).ToList();
        return found.Concat(ordered.Except(found)).Select(m => (m, (double?)null)).ToList();
    }

    private void Audit(string agentKey, string model, string summary, string? error, int? tokens, Stopwatch clock)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        double seconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        db.AiCalls.Add(new AiCall
        {
            CreatedUtc = now - clock.Elapsed,
            CompletedUtc = now,
            AgentKey = AiCatalog.Memory,
            Tier = "embed",
            Source = "memory",
            RequestedBy = agentKey,
            ChainJson = JsonSerializer.Serialize(new[] { model }),
            Model = error is null ? model : string.Empty,
            Outcome = error is null ? AiCallOutcome.Ok : AiCallOutcome.Failed,
            Error = error ?? string.Empty,
            Seconds = seconds,
            TotalTokens = tokens,
            PromptTokens = tokens,
            Summary = Cut(summary, 200),
            Answer = summary,
            AttemptsJson = JsonSerializer.Serialize(new[] { new { model, outcome = error ?? "ok", seconds, httpStatus = (int?)null, round = 1 } }),
        });
    }

    /// <summary>What a memory is embedded as: its text, and the question it came from.</summary>
    public static string EmbedText(AiMemory m) => m.Context.Length > 0 ? $"{m.Text}\n(asked: {m.Context})" : m.Text;

    private static int Size(AiMemory m) => m.Text.Length + m.Context.Length + Overhead;

    /// <summary>Corrections first: the owner said exactly what was wrong. Then notes, then lessons.</summary>
    private static int KindOrder(string kind) => kind switch
    {
        AiMemoryKind.Correction => 0,
        AiMemoryKind.Note => 1,
        _ => 2,
    };

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
