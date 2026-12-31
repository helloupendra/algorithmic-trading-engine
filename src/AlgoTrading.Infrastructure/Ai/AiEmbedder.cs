using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Ai;

/// <summary>Whether the embedding model answered when it was last asked, and what it said when it did not.</summary>
public sealed record AiEmbeddingAnswer(bool Ok, string Error, DateTime Utc);

/// <summary>
/// The desk's embeddings, for the docs search and the agents' memory: which model makes the vectors now, and the
/// call to it, whichever provider serves it.
/// </summary>
/// <remarks>
/// <para>
/// Vectors from two models cannot be compared (they are not even the same length), so one model is active at a time
/// and every reader uses only that model's vectors. The active model is NVIDIA's
/// (<see cref="AiCatalog.EmbeddingModel"/>) until the re-embedding (<see cref="AiReembedder"/>) has made every
/// memory's and every doc passage's vector with its <see cref="Target"/>: the desk's own model
/// (<see cref="LocalEmbeddingClient"/>) where it is installed, else Bedrock's Titan. Only then does it store that model
/// as active (<see cref="ActiveModelKey"/>). Until then, and whenever that provider is switched off again, search and
/// memory work as before.
/// </para>
/// <para>
/// A vector whose model is not the active one is made again when it is next needed: the doc indexer re-embeds such
/// passages on its next run, and a memory is re-embedded when it is next ranked.
/// </para>
/// <para>
/// While the active model does not answer, search and memory go by words (<see cref="AiWordSearch"/>). They ask the
/// model again only <see cref="RetryAfter"/> after a failure (<see cref="Resting"/>), so a question never waits on a
/// model that has just failed; the first answer brings the search by meaning back.
/// </para>
/// </remarks>
public sealed class AiEmbedder(
    NvidiaChatClient nvidia, IOptionsMonitor<AiSettings> settings, BedrockEmbeddingClient? bedrock = null, TimeProvider? time = null,
    LocalEmbeddingClient? local = null)
{
    /// <summary>How long after a failure a search asks the model again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile AiEmbeddingAnswer? _last;

    /// <summary>What the model answered last in this process; null until it is first asked.</summary>
    public AiEmbeddingAnswer? Last => _last;

    /// <summary>Whether the model failed a moment ago: a search goes by words without asking it.</summary>
    public bool Resting => _last is { Ok: false } last && _time.GetUtcNow().UtcDateTime - last.Utc < RetryAfter;

    /// <summary>The <c>system_settings</c> row naming the active embedding model, written by the re-embedding alone.</summary>
    public const string ActiveModelKey = "ai.embedding.model";

    /// <summary>The model the re-embedding switches to: the desk's own where it is installed, else Bedrock's Titan, as a chain names it.</summary>
    public string Target =>
        local is { Ready: true } ? AiCatalog.LocalEmbeddingModel : AiCatalog.BedrockPrefix + settings.CurrentValue.Bedrock.EmbeddingModel;

    /// <summary>Why the re-embedding cannot run now; null when it can.</summary>
    public string? TargetProblem => CanEmbed(Target)
        ? null
        : "There is no embedding model to switch to: the desk's own is not on this server (python tools/embed_texts.py --download), and Amazon Bedrock is off (Ai:Bedrock:Enabled is false).";

    /// <summary>
    /// The active model: the stored one while its provider is on, else NVIDIA's (the behaviour before the others). The
    /// desk's own model stays active even where its files are missing: that is said, not covered up by another model.
    /// </summary>
    public static string Resolve(string? stored, AiSettings s) =>
        stored is { Length: > 0 } model && Available(model, s) ? model : AiCatalog.EmbeddingModel;

    private static bool Available(string model, AiSettings s) =>
        AiCatalog.IsLocal(model) ? s.LocalEmbedding.Enabled : AiCatalog.IsBedrock(model) ? s.Bedrock.Enabled : s.KeyConfigured;

    public async Task<string> ActiveModelAsync(TradingDbContext db, CancellationToken cancellationToken)
    {
        string? stored = await db.SystemSettings.AsNoTracking()
            .Where(x => x.Key == ActiveModelKey)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);
        return Resolve(stored, settings.CurrentValue);
    }

    /// <summary>Whether <paramref name="model"/> can be asked now: NVIDIA's with its key, Bedrock's while Bedrock is on, the desk's own where it is installed.</summary>
    public bool CanEmbed(string model) =>
        AiCatalog.IsLocal(model) ? local is { Ready: true } : Available(model, settings.CurrentValue) && (!AiCatalog.IsBedrock(model) || bedrock is not null);

    /// <summary>
    /// Vectors for <paramref name="inputs"/>, in order. <paramref name="inputType"/> (<c>passage</c> or <c>query</c>)
    /// matters to Nemotron Embed and to the desk's own model; Titan embeds both alike. Throws <see cref="AiAttemptFailedException"/> on any failure.
    /// </summary>
    public async Task<(IReadOnlyList<float[]> Vectors, int? Tokens)> EmbedAsync(
        string model, IReadOnlyList<string> inputs, string inputType, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await AskAsync(model, inputs, inputType, cancellationToken);
            _last = new AiEmbeddingAnswer(true, string.Empty, _time.GetUtcNow().UtcDateTime);
            return answer;
        }
        catch (AiAttemptFailedException ex) when (ex.HttpStatus != RefusedStatus)
        {
            // A refused text says nothing about the model: it answered.
            _last = new AiEmbeddingAnswer(false, ex.Outcome, _time.GetUtcNow().UtcDateTime);
            throw;
        }
    }

    private Task<(IReadOnlyList<float[]> Vectors, int? Tokens)> AskAsync(
        string model, IReadOnlyList<string> inputs, string inputType, CancellationToken cancellationToken)
    {
        if (AiCatalog.IsLocal(model))
        {
            return local?.EmbedAsync(inputs, inputType, cancellationToken)
                ?? throw new AiAttemptFailedException("the desk's own embedding model is not on this server");
        }

        if (!AiCatalog.IsBedrock(model)) return nvidia.EmbedAsync(model, inputs, inputType, cancellationToken);
        if (bedrock is null || !settings.CurrentValue.Bedrock.Enabled)
        {
            throw new AiAttemptFailedException("Amazon Bedrock is off (Ai:Bedrock:Enabled is false)");
        }

        return bedrock.EmbedAsync(AiCatalog.BedrockModelId(model), inputs, cancellationToken);
    }

    /// <summary>The status NVIDIA answers when its content screening refuses an input (seen from nemotron-3.5-embed-1b).</summary>
    public const int RefusedStatus = 422;

    /// <summary>
    /// As <see cref="EmbedAsync"/>, except that a text the provider's content screening refuses gets an empty vector
    /// instead of failing the others: a refused batch is halved until each refused text stands alone. On 7 Dec 2026
    /// nemotron-3.5-embed-1b refused 44 of the docs' 1,951 passages, and one in each batch of 48 had failed the whole
    /// index. Any other failure throws as before.
    /// </summary>
    public async Task<(IReadOnlyList<float[]> Vectors, int? Tokens, int Refused)> EmbedSkippingRefusedAsync(
        string model, IReadOnlyList<string> inputs, string inputType, CancellationToken cancellationToken)
    {
        try
        {
            var (vectors, tokens) = await EmbedAsync(model, inputs, inputType, cancellationToken);
            return (vectors, tokens, 0);
        }
        catch (AiAttemptFailedException ex) when (ex.HttpStatus == RefusedStatus)
        {
            if (inputs.Count == 1) return ([Array.Empty<float>()], null, 1);
            int half = inputs.Count / 2;
            var first = await EmbedSkippingRefusedAsync(model, inputs.Take(half).ToList(), inputType, cancellationToken);
            var second = await EmbedSkippingRefusedAsync(model, inputs.Skip(half).ToList(), inputType, cancellationToken);
            int? tokens = first.Tokens is null && second.Tokens is null ? null : (first.Tokens ?? 0) + (second.Tokens ?? 0);
            return ([.. first.Vectors, .. second.Vectors], tokens, first.Refused + second.Refused);
        }
    }
}
