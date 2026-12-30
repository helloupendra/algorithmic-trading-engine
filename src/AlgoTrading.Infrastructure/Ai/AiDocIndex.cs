using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlgoTrading.Infrastructure.Ai;

/// <summary>A passage the search found. The score is its cosine similarity to the query, or its share of a perfect match by words.</summary>
public sealed record AiDocHit(string Path, string Heading, string Text, double Score);

/// <summary>What a search found, best first, and whether it went by words because no embedding model answered.</summary>
public sealed record AiDocFound(IReadOnlyList<AiDocHit> Hits, bool ByWords);

/// <summary>What the search index holds. <c>Waiting</c>: the passages with no vector of the active model yet, found by words only.</summary>
public sealed record AiDocIndexStatus(int Files, int Passages, DateTime? IndexedUtc, string Model, int Waiting);

/// <summary>
/// The docs' passages and their vectors, in memory, and the search over them:
/// the query is embedded as a query and compared with every passage. While no
/// embedding model answers, the search goes by words instead.
/// </summary>
/// <remarks>
/// <para>
/// The corpus is the repo's <c>docs/</c> (about 2,000 passages of 2,048
/// floats, some 16 MB), so a plain cosine over all of it is milliseconds and
/// needs no vector index. Loaded from <c>ai_doc_chunks</c> on first use and
/// again after the indexer changes it. Only the active embedding model's
/// vectors are compared, and the query is embedded by that model
/// (<see cref="AiEmbedder"/>).
/// </para>
/// <para>
/// Every passage's text is here whether it has a vector or not, so the search
/// by words (<see cref="AiWordSearch"/>) covers all of the docs as they are now.
/// It answers when the model fails, when it failed a moment ago, and when no
/// passage has a vector. An answer from the model brings the search by meaning
/// back; nothing has to be switched.
/// </para>
/// </remarks>
public sealed class AiDocIndex(IServiceScopeFactory scopes, NvidiaChatClient client, AiEmbedder? embedder = null)
{
    /// <param name="Unit">The active model's vector; null when the passage has none.</param>
    /// <param name="Waiting">No vector yet, and one is still to be made (not one the provider's screening refused).</param>
    private sealed record Entry(string Path, string Heading, string Text, float[]? Unit, bool Waiting);

    private sealed record Loaded(IReadOnlyList<Entry> Entries, AiWordSearch Words, DateTime? IndexedUtc, string Model);

    private readonly SemaphoreSlim _load = new(1, 1);
    private volatile Loaded? _loaded;

    /// <summary>The embeddings' door, for this index and its indexer; NVIDIA's alone when none is given.</summary>
    public AiEmbedder Embedder { get; } = embedder ?? new AiEmbedder(client, client.Settings);

    /// <summary>After the indexer changed the table: the next search reloads.</summary>
    public void Invalidate() => _loaded = null;

    public async Task<AiDocIndexStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(cancellationToken);
        return new AiDocIndexStatus(loaded.Entries.Select(e => e.Path).Distinct().Count(), loaded.Entries.Count, loaded.IndexedUtc,
            loaded.Model, loaded.Entries.Count(e => e.Waiting));
    }

    /// <summary>The <paramref name="limit"/> passages closest to <paramref name="query"/>, best first; none when the index is empty.</summary>
    public async Task<AiDocFound> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(cancellationToken);
        if (loaded.Entries.Count == 0) return new AiDocFound([], false);

        if (loaded.Entries.Any(e => e.Unit is not null) && Embedder.CanEmbed(loaded.Model) && !Embedder.Resting)
        {
            try
            {
                var (vectors, _) = await Embedder.EmbedAsync(loaded.Model, [query], "query", cancellationToken);
                var q = Unit(vectors[0]);
                return new AiDocFound(loaded.Entries
                    .Where(e => e.Unit is not null)
                    .Select(e => (e, score: Dot(q, e.Unit!)))
                    .OrderByDescending(x => x.score)
                    .Take(limit)
                    .Select(x => Hit(x.e, x.score))
                    .ToList(), false);
            }
            catch (AiAttemptFailedException)
            {
                // The embedder keeps what it said, for the pages; the words answer below.
            }
        }

        return new AiDocFound(loaded.Words.Search(query).Take(limit).Select(x => Hit(loaded.Entries[x.Index], x.Score)).ToList(), true);
    }

    private static AiDocHit Hit(Entry e, double score) => new(e.Path, e.Heading, e.Text, Math.Round(score, 4));

    /// <summary>Every passage, with the active model's vector where it has one: read again after the indexer or the re-embedding changed them, or when the active model changed.</summary>
    private async Task<Loaded> LoadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        string model = await Embedder.ActiveModelAsync(db, cancellationToken);
        if (_loaded is { } ready && ready.Model == model) return ready;
        await _load.WaitAsync(cancellationToken);
        try
        {
            if (_loaded is { } again && again.Model == model) return again;
            var rows = await db.AiDocChunks.AsNoTracking()
                .OrderBy(c => c.Path).ThenBy(c => c.Ordinal)
                .Select(c => new { c.Path, c.Heading, c.Text, c.Embedding, c.Model, c.IndexedUtc })
                .ToListAsync(cancellationToken);
            var entries = rows
                .Select(r => new Entry(r.Path, r.Heading, r.Text, r.Model == model && r.Embedding.Length > 0 ? Unit(r.Embedding) : null, r.Model != model))
                .ToList();
            var loaded = new Loaded(
                entries,
                // The heading twice: a passage under "Kill switch" is about it even when its text never says so.
                new AiWordSearch(entries.Select(e => $"{e.Heading}\n{e.Heading}\n{e.Text}").ToList()),
                rows.Count == 0 ? null : DateTime.SpecifyKind(rows.Max(r => r.IndexedUtc), DateTimeKind.Utc),
                model);
            _loaded = loaded;
            return loaded;
        }
        finally
        {
            _load.Release();
        }
    }

    public static float[] Unit(float[] v)
    {
        double norm = Math.Sqrt(v.Sum(x => (double)x * x));
        return norm == 0 ? v : v.Select(x => (float)(x / norm)).ToArray();
    }

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++) sum += a[i] * b[i];
        return sum;
    }
}
