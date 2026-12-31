namespace AlgoTrading.Infrastructure.Ai;

/// <summary>What an answer added to a bill, and why.</summary>
/// <param name="Basis">One of the constants of <see cref="AiCosts"/>.</param>
/// <param name="Usd">US dollars; 0 when it added nothing, null when it cost something and no price is known.</param>
public readonly record struct AiCost(string Basis, decimal? Usd);

/// <summary>
/// The money side of an <see cref="Domain.Entities.AiCall"/>: which calls add to a bill, and how much.
/// </summary>
/// <remarks>
/// Since 7 Dec 2026 every model the desk asks is Claude through the Claude Code CLI, signed in with the owner's own
/// subscription (<see cref="AiClaudeCodeSettings"/>), so a call adds nothing to any bill; the subscription's monthly
/// fee is paid whatever the desk asks. A call to Bedrock is billed by the token, and priced here from the list prices
/// the settings hold. A model with no known price is said to be unpriced, never shown as free.
/// </remarks>
public static class AiCosts
{
    /// <summary>Covered by the owner's Claude subscription: nothing extra.</summary>
    public const string Subscription = "subscription";

    /// <summary>A provider's free tier, or a model on the desk's own server.</summary>
    public const string Free = "free";

    /// <summary>Billed by the token; the amount is an estimate from list prices.</summary>
    public const string Metered = "metered";

    /// <summary>Billed, but no price is known here.</summary>
    public const string Unpriced = "unpriced";

    /// <summary>No model answered, so nothing was billed.</summary>
    public const string None = "none";

    private const decimal Million = 1_000_000m;

    /// <summary>
    /// What <paramref name="model"/> billed for these tokens. Tokens read from a prompt cache are counted at the full
    /// input price, as the call's row does not keep them apart: the estimate is never below the bill.
    /// </summary>
    public static AiCost Of(string? model, long promptTokens, long completionTokens, AiSettings settings)
    {
        if (string.IsNullOrWhiteSpace(model)) return new(None, 0m);
        if (model.StartsWith(AiCatalog.ClaudeCodePrefix, StringComparison.Ordinal)) return new(Subscription, 0m);
        if (model.StartsWith(AiCatalog.BedrockPrefix, StringComparison.Ordinal))
            return Priced(settings.Bedrock.Prices, model[AiCatalog.BedrockPrefix.Length..], promptTokens, completionTokens);
        if (model.StartsWith(AiCatalog.BedrockOpenPrefix, StringComparison.Ordinal))
            return Priced(settings.BedrockOpen.Prices, model[AiCatalog.BedrockOpenPrefix.Length..], promptTokens, completionTokens);
        if (AiCatalog.IsLocal(model)) return new(Free, 0m);
        // NVIDIA's ids are "owner/model"; its developer tier is free. Any other prefix ("polly:") is a paid service.
        return model.Contains('/') && !model.Contains(':') ? new(Free, 0m) : new(Unpriced, null);
    }

    private static AiCost Priced(IReadOnlyDictionary<string, AiModelPrice> prices, string id, long prompt, long completion)
    {
        // An inference-profile id carries its region first ("us.anthropic.claude-opus-5-5").
        var price = prices.FirstOrDefault(p => id.Equals(p.Key, StringComparison.Ordinal) || id.EndsWith("." + p.Key, StringComparison.Ordinal)).Value;
        return price is null ? new(Unpriced, null) : new(Metered, (prompt * price.Input + completion * price.Output) / Million);
    }
}
