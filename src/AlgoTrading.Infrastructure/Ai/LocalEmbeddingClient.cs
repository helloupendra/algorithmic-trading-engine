using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Ai;

/// <summary>
/// The helper that holds the desk's own embedding model (<c>tools/embed_texts.py</c>): one JSON request a line, one JSON
/// answer a line. The seam the tests replace; the API starts the real one.
/// </summary>
public interface ILocalEmbeddingHost
{
    /// <summary>Whether the model's files are on this machine.</summary>
    bool Installed { get; }

    /// <summary>
    /// The helper's answer to <paramref name="request"/>, starting it first when it is not running. Throws
    /// <see cref="AiAttemptFailedException"/> when it does not start, does not answer in time or goes away.
    /// </summary>
    Task<string> AskAsync(string request, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// The desk's own embedding model, <see cref="AiCatalog.LocalEmbeddingModel"/>: small enough for the server's CPU, no
/// key, no bill, and nothing leaves the machine.
/// </summary>
/// <remarks>
/// It came on 1 Jan 2027. NVIDIA's hosted embedding models had answered nothing since 12 Dec 2026 (degraded, or
/// retired), and for three weeks search and memory went by words.
/// </remarks>
public sealed class LocalEmbeddingClient(ILocalEmbeddingHost host, IOptionsMonitor<AiSettings> settings)
{
    /// <summary>A question is waited on by someone; a batch of passages is not.</summary>
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20), PassagesTimeout = TimeSpan.FromSeconds(180);

    /// <summary>Whether it can be asked: switched on, and its files are here.</summary>
    public bool Ready => settings.CurrentValue.LocalEmbedding.Enabled && host.Installed;

    public async Task<(IReadOnlyList<float[]> Vectors, int? Tokens)> EmbedAsync(
        IReadOnlyList<string> inputs, string inputType, CancellationToken cancellationToken)
    {
        if (!settings.CurrentValue.LocalEmbedding.Enabled) throw new AiAttemptFailedException("the desk's own embedding model is switched off (Ai:LocalEmbedding:Enabled is false)");
        if (!host.Installed) throw new AiAttemptFailedException("the desk's own embedding model is not on this server");

        bool query = inputType == "query";
        var request = new JsonObject
        {
            ["kind"] = query ? "query" : "passage",
            ["texts"] = new JsonArray(inputs.Select(i => (JsonNode)i).ToArray()),
        };
        string line = await host.AskAsync(request.ToJsonString(), query ? QueryTimeout : PassagesTimeout, cancellationToken);

        try
        {
            var answer = JsonNode.Parse(line);
            if (answer?["error"]?.GetValue<string>() is { } error) throw new AiAttemptFailedException(error);
            var vectors = (answer?["vectors"] as JsonArray ?? [])
                .Select(v => (v as JsonArray ?? []).Select(x => x!.GetValue<float>()).ToArray())
                .ToList();
            if (vectors.Count != inputs.Count || vectors.Any(v => v.Length == 0)) throw new AiAttemptFailedException("the answer's vectors do not match the inputs");
            return (vectors, answer?["tokens"]?.GetValue<int>());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new AiAttemptFailedException("the answer was not the JSON expected");
        }
    }
}
