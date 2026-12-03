using System.Globalization;
using AlgoTrading.Infrastructure.Services;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// A gateway call's query string, read strictly: an unknown parameter, one given twice, a number out of range or a
/// date that does not parse is refused with a sentence that says what is accepted, never silently ignored.
/// </summary>
/// <remarks>
/// The caller is a language model. A misspelt <c>limt=5</c> that was ignored would come back as 50 rows it did not
/// ask for, and it would not know why; a 400 that names the parameters lets it correct itself on the next call.
/// </remarks>
public sealed class DataGatewayQuery(IQueryCollection query, DateTime nowUtc)
{
    public DateTime NowUtc { get; } = nowUtc;

    /// <summary>Today, as an IST date.</summary>
    public DateOnly Today => IstTime.DateOf(NowUtc);

    /// <summary>Refuses any parameter not in <paramref name="names"/>, and any given more than once.</summary>
    public void Only(params string[] names)
    {
        foreach (var (key, values) in query)
        {
            if (!names.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                throw DataGatewayRefusal.BadRequest(names.Length == 0
                    ? $"'{key}' is not a parameter: this endpoint takes none."
                    : $"'{key}' is not a parameter of this endpoint. It takes: {string.Join(", ", names)}.");
            }

            if (values.Count > 1) throw DataGatewayRefusal.BadRequest($"Give '{key}' once.");
        }
    }

    /// <summary>The trimmed value, or null when absent or blank; refused when longer than <paramref name="maxLength"/>.</summary>
    public string? Text(string name, int maxLength)
    {
        string? value = query.TryGetValue(name, out var values) ? values.ToString().Trim() : null;
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length <= maxLength ? value : throw DataGatewayRefusal.BadRequest($"{name} is {maxLength} characters at most.");
    }

    /// <summary>The value when present; refused when absent.</summary>
    public string Required(string name, int maxLength, string example) =>
        Text(name, maxLength) ?? throw DataGatewayRefusal.BadRequest($"{name} is required, for example {name}={example}.");

    /// <summary>A whole number in [<paramref name="min"/>, <paramref name="max"/>], or null when absent.</summary>
    public int? Int(string name, int min, int max)
    {
        string? text = Text(name, 12);
        if (text is null) return null;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max
            ? value
            : throw DataGatewayRefusal.BadRequest($"{name} is a whole number from {min} to {max}.");
    }

    /// <summary>One of <paramref name="allowed"/> (any casing), as spelt there; null when absent.</summary>
    public string? OneOf(string name, params string[] allowed)
    {
        string? text = Text(name, 40);
        if (text is null) return null;
        return allowed.FirstOrDefault(a => string.Equals(a, text, StringComparison.OrdinalIgnoreCase))
               ?? throw DataGatewayRefusal.BadRequest($"{name} is one of: {string.Join(", ", allowed)}.");
    }

    /// <summary>An IST date: yyyy-MM-dd, "today" or "yesterday"; null when absent.</summary>
    public DateOnly? Date(string name)
    {
        string? text = Text(name, 20);
        if (text is null) return null;
        if (string.Equals(text, "today", StringComparison.OrdinalIgnoreCase)) return Today;
        if (string.Equals(text, "yesterday", StringComparison.OrdinalIgnoreCase)) return Today.AddDays(-1);
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : throw DataGatewayRefusal.BadRequest($"{name} is a date as yyyy-MM-dd (IST), or today or yesterday.");
    }

    /// <summary>
    /// A moment, as UTC: "now"; an IST wall-clock time "yyyy-MM-dd HH:mm" (or with a T, or seconds); a time with its
    /// offset or Z; or a bare IST date, read as that day's end. Null when absent.
    /// </summary>
    public DateTime? Instant(string name)
    {
        string? text = Text(name, 40);
        if (text is null) return null;
        if (string.Equals(text, "now", StringComparison.OrdinalIgnoreCase)) return NowUtc;

        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return IstTime.StartOfDayUtc(day.AddDays(1)).AddSeconds(-1);

        string[] istFormats = ["yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss"];
        if (DateTime.TryParseExact(text, istFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ist))
            return IstTime.FromIst(ist);

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamped)
            && (text.EndsWith('Z') || text.EndsWith('z') || text.LastIndexOfAny(['+', '-']) > 10))
            return stamped.UtcDateTime;

        throw DataGatewayRefusal.BadRequest($"{name} is a time as yyyy-MM-dd HH:mm (IST), an ISO time with its offset, a date, or now.");
    }

    /// <summary>An IST time of day, HH:mm; null when absent.</summary>
    public TimeOnly? Clock(string name)
    {
        string? text = Text(name, 8);
        if (text is null) return null;
        return TimeOnly.TryParseExact(text, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : throw DataGatewayRefusal.BadRequest($"{name} is a time of day as HH:mm (IST).");
    }

    /// <summary>
    /// A range of IST dates ending on <paramref name="toName"/> (today by default) and starting on
    /// <paramref name="fromName"/> (<paramref name="defaultDays"/> days before by default), at most
    /// <paramref name="maxDays"/> days long and not in the future.
    /// </summary>
    public (DateOnly From, DateOnly To) Range(string fromName, string toName, int defaultDays, int maxDays)
    {
        var to = Date(toName) ?? Today;
        var from = Date(fromName) ?? to.AddDays(-(defaultDays - 1));
        if (to > Today) throw DataGatewayRefusal.BadRequest($"{toName} is in the future; today is {DataGatewayFormat.Date(Today)} (IST).");
        if (from > to) throw DataGatewayRefusal.BadRequest($"{fromName} is after {toName}.");
        if (to.DayNumber - from.DayNumber + 1 > maxDays)
            throw DataGatewayRefusal.BadRequest($"From {fromName} to {toName} is at most {maxDays} days; ask for a shorter range.");
        return (from, to);
    }
}
