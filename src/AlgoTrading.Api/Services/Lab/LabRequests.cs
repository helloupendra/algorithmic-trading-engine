// src/AlgoTrading.Api/Services/Lab/LabRequests.cs
using System.Globalization;
using System.Text.Json;
using AlgoTrading.Contracts.Lab;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>
/// The checks a Lab request passes before anything is stored or started, each answering with the message the
/// console shows. Plain functions, so every rule is tested without a host.
/// </summary>
public static class LabRequests
{
    public const int MaxNameLength = 120;

    /// <summary>A strategy in words: a page or two. Anything longer is not a strategy someone wrote.</summary>
    public const int MaxTextLength = 20_000;

    /// <summary>A spec is a few hundred bytes; this is room for many conditions, and a stop for a pasted file.</summary>
    public const int MaxSpecLength = 100_000;

    /// <summary>The checked parts of a strategy save.</summary>
    public sealed record StrategyInput(string Name, string Text, string? SpecJson);

    /// <summary>The checked parts of a new run, before its spec is checked by lab_tool.py.</summary>
    public sealed record RunInput(string? Name, JsonElement Spec, DateOnly From, DateOnly To);

    /// <summary>POST and PUT strategies: a name, and the words, the spec or both.</summary>
    public static string? ValidateStrategy(SaveLabStrategyRequest? request, out StrategyInput? input)
    {
        input = null;
        if (request is null) return "A request body is required.";

        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0) return "name is required.";
        if (name.Length > MaxNameLength) return $"name is at most {MaxNameLength} characters.";

        var text = request.Text ?? string.Empty;
        if (text.Length > MaxTextLength) return $"text is at most {MaxTextLength:N0} characters.";

        string? specJson = null;
        if (request.Spec is { ValueKind: not JsonValueKind.Null } spec)
        {
            if (ValidateSpec(spec) is { } specError) return specError;
            specJson = spec.GetRawText();
        }

        if (text.Trim().Length == 0 && specJson is null)
            return "A strategy needs its words (text), its spec, or both.";

        input = new StrategyInput(name, text, specJson);
        return null;
    }

    /// <summary>POST parse: the words to read.</summary>
    public static string? ValidateParse(LabParseRequest? request, out string text)
    {
        text = request?.Text?.Trim() ?? string.Empty;
        if (text.Length == 0) return "text is required: the strategy in your own words.";
        if (text.Length > MaxTextLength) return $"text is at most {MaxTextLength:N0} characters.";
        return null;
    }

    /// <summary>POST check: one spec object.</summary>
    public static string? ValidateCheck(LabCheckRequest? request, out JsonElement spec)
    {
        spec = default;
        if (request?.Spec is not { } given || given.ValueKind == JsonValueKind.Null) return "spec is required.";
        if (ValidateSpec(given) is { } error) return error;
        spec = given;
        return null;
    }

    /// <summary>POST runs: a spec object and an IST period, first day on or before the last.</summary>
    public static string? ValidateRun(StartLabRunRequest? request, out RunInput? input)
    {
        input = null;
        if (request is null) return "A request body is required.";

        if (request.Spec is not { } spec || spec.ValueKind == JsonValueKind.Null) return "spec is required.";
        if (ValidateSpec(spec) is { } specError) return specError;

        var name = request.Name?.Trim();
        if (name is { Length: > MaxNameLength }) return $"name is at most {MaxNameLength} characters.";

        if (request.StrategyId is <= 0) return "strategyId must be a saved strategy's id, or left out.";

        if (!TryParseDate(request.From, out var from)) return "from is required (yyyy-MM-dd).";
        if (!TryParseDate(request.To, out var to)) return "to is required (yyyy-MM-dd).";
        if (to < from) return "to must be on or after from.";

        input = new RunInput(string.IsNullOrEmpty(name) ? null : name, spec, from, to);
        return null;
    }

    /// <summary>
    /// The period against what is stored, when that is known: a run outside the days with data could only skip
    /// every trade for "no option price". Null when it fits.
    /// </summary>
    public static string? ValidatePeriod(DateOnly from, DateOnly to, LabCoverageResponse? coverage)
    {
        if (coverage is null) return null;

        var (first, last) = LabCoverage.Runnable(coverage);
        if (first is { } f && from < f)
            return $"{coverage.Underlying} data starts on {f:yyyy-MM-dd}; from {from:yyyy-MM-dd} is before it.";
        if (last is { } l && to > l)
            return $"{coverage.Underlying} data ends on {l:yyyy-MM-dd}; to {to:yyyy-MM-dd} is after it.";
        return null;
    }

    /// <summary>POST runs/{id}/progress: 0–100 (clamped, rounded) and an optional line.</summary>
    public static string? ValidateProgress(LabProgressRequest? request, out int progress, out string? message)
    {
        progress = 0;
        message = null;
        if (request?.Progress is not { } value) return "progress is required (0–100).";

        progress = (int)Math.Round(Math.Clamp(value, 0m, 100m), MidpointRounding.AwayFromZero);
        message = Clip(request.Message, 500);
        return null;
    }

    /// <summary>POST runs/{id}/complete: the report, one JSON object.</summary>
    public static string? ValidateComplete(LabCompleteRequest? request, out string resultJson)
    {
        resultJson = string.Empty;
        if (request?.Result is not { ValueKind: JsonValueKind.Object } result) return "result is required: the report as one JSON object.";
        resultJson = result.GetRawText();
        return null;
    }

    /// <summary>POST runs/{id}/fail: the reason; an empty one is recorded as such rather than refused.</summary>
    public static string ValidateFail(LabFailRequest? request)
        => Clip(request?.Error, 4000) ?? "The runner reported a failure without a reason.";

    private static string? ValidateSpec(JsonElement spec)
    {
        if (spec.ValueKind != JsonValueKind.Object) return "spec must be one JSON object.";
        if (spec.GetRawText().Length > MaxSpecLength) return $"spec is at most {MaxSpecLength:N0} characters of JSON.";
        return null;
    }

    private static string? Clip(string? text, int max)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    internal static bool TryParseDate(string? text, out DateOnly date)
        => DateOnly.TryParseExact((text ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
