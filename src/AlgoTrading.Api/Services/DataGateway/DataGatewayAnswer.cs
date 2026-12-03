using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// Every gateway answer's envelope: what the data is, its own time and source, the question as understood, how many
/// rows came and whether there were more. Shaped for a language model to read in one go.
/// </summary>
/// <remarks>
/// <see cref="AsOfIst"/> is the data's time, not the request's: the newest headline's, the snapshot's, the last bar's.
/// A model told "as of 15:30 yesterday" says so instead of presenting it as now. Times are IST wall-clock
/// ("2026-12-03 15:30"), every field that holds one ends in <c>Ist</c>, and nulls are left out.
/// </remarks>
public sealed class DataGatewayAnswer
{
    public required string Dataset { get; init; }

    /// <summary>The data's own time, IST: "2026-12-03 15:30". Null when there is no data.</summary>
    public string? AsOfIst { get; init; }

    public required string Source { get; init; }

    /// <summary>The parameters as the gateway understood them: the resolved symbol, the dates, the limit.</summary>
    public required object Query { get; init; }

    /// <summary>Rows in <see cref="Items"/> (or the parts of <see cref="Data"/>).</summary>
    public int Rows { get; init; }

    /// <summary>True when more rows matched than were sent: narrow the question or raise the limit.</summary>
    public bool Truncated { get; init; }

    public string? Note { get; init; }

    public object? Summary { get; init; }

    public object? Items { get; init; }

    public object? Data { get; init; }
}

/// <summary>A question the gateway will not answer as asked: the status and the reason, in words a model can act on.</summary>
public sealed class DataGatewayRefusal(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    public static DataGatewayRefusal BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);

    public static DataGatewayRefusal NotFound(string message) => new(StatusCodes.Status404NotFound, message);
}

/// <summary>How the gateway writes JSON: camelCase, nulls left out, ₹ and &amp; as themselves.</summary>
public static class DataGatewayJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonResult Result(int status, object value) => new(value, Options) { StatusCode = status };
}

/// <summary>How the gateway rounds and writes times: sensibly for a reader, never a 16-digit fraction.</summary>
internal static class DataGatewayFormat
{
    /// <summary>"2026-12-03 15:30", IST.</summary>
    public static string? Ist(DateTime? utc) =>
        utc is DateTime at ? IstTime.ToIst(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>"15:30", IST.</summary>
    public static string Clock(DateTime utc) =>
        IstTime.ToIst(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public static string Date(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Prices and rupees: two decimals.</summary>
    public static decimal? Money(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;

    /// <summary>Percent and percentage points: two decimals.</summary>
    public static decimal? Percent(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;

    /// <summary>Ratios (PCR, PE, delta): two decimals.</summary>
    public static decimal? Ratio(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;

    /// <summary>The change from <paramref name="from"/> to <paramref name="to"/> in percent; null without a base.</summary>
    public static decimal? Change(decimal? from, decimal? to) =>
        from is decimal a && a != 0 && to is decimal b ? Percent((b - a) / a * 100m) : null;

    /// <summary>Free text cut to <paramref name="max"/> characters.</summary>
    public static string? Text(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        return t.Length <= max ? t : t[..(max - 1)] + "…";
    }
}
