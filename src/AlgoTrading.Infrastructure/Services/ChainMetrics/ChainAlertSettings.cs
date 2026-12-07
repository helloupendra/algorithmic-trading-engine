using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The option-chain alerts' switches and thresholds, kept as one JSON value in
/// <c>system_settings</c> under <see cref="Key"/> so the page can show and
/// change them without a deploy.
/// </summary>
/// <remarks>
/// The defaults were set on recorded days (2 and 7 Dec 2026):
/// <list type="bullet">
/// <item>ATM IV moved by more than one vol point in five minutes once in five
/// index-days (NIFTY, 7 Dec, 12:20); the 99th percentile of five-minute moves
/// was 0.9 points on NIFTY's busiest day and under 0.5 on the others.</item>
/// <item>A strike's OI moving 25% in 15 minutes and by 4% of its side's open
/// interest across the money ±10 strikes happened at 6 NIFTY strike-sides a day,
/// 4 SENSEX and none on BANKNIFTY; looser, at 1% of the side, it was 18 to 27
/// a day on NIFTY.</item>
/// </list>
/// </remarks>
public sealed record ChainAlertSettings
{
    public const string Key = "option_chain.alerts";

    public static readonly ChainAlertSettings Default = new();

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>The index breaking the day's straddle band (the wide band on expiry day).</summary>
    public bool BandBreak { get; init; } = true;

    /// <summary>Our ATM IV moving by <see cref="IvJumpPoints"/> within <see cref="IvJumpMinutes"/>.</summary>
    public bool IvJump { get; init; } = true;
    public double IvJumpPoints { get; init; } = 1.0;
    public int IvJumpMinutes { get; init; } = 5;

    /// <summary>A strike's OI building or unwinding unusually fast.</summary>
    public bool OiSurge { get; init; } = true;

    /// <summary>The change, as a share of the strike's own OI before it.</summary>
    public double OiSurgePercent { get; init; } = 25;

    /// <summary>The change, as a share of its side's OI across the strikes watched, so a thin strike doubling is not news.</summary>
    public double OiSurgeSidePercent { get; init; } = 4;
    public int OiSurgeMinutes { get; init; } = 15;

    /// <summary>Strikes either side of the index that are watched.</summary>
    public int OiSurgeStrikes { get; init; } = 10;

    /// <summary>No chain capture for <see cref="RecorderStallMinutes"/> while the market is open; to the system channel.</summary>
    public bool RecorderStall { get; init; } = true;
    public int RecorderStallMinutes { get; init; } = 3;

    /// <summary>Off: alerts are recorded on the page only.</summary>
    public bool Telegram { get; init; } = true;

    public IReadOnlyList<string> Underlyings { get; init; } = ["NIFTY", "BANKNIFTY", "SENSEX"];

    /// <summary>
    /// The stored value, or the defaults when there is none. A value that does
    /// not parse gives the defaults and <paramref name="problem"/> says so; a
    /// missing field takes its default.
    /// </summary>
    public static ChainAlertSettings Parse(string? json, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            var parsed = JsonSerializer.Deserialize<ChainAlertSettings>(json, Json);
            if (parsed is null)
            {
                problem = $"{Key} is empty; the defaults apply.";
                return Default;
            }

            return parsed.Normalised();
        }
        catch (JsonException ex)
        {
            problem = $"{Key} does not parse ({ex.Message}); the defaults apply.";
            return Default;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Every number inside a sane range, and the underlyings upper case, once each.</summary>
    public ChainAlertSettings Normalised() => this with
    {
        IvJumpPoints = Clamp(IvJumpPoints, 0.25, 20, Default.IvJumpPoints),
        IvJumpMinutes = Math.Clamp(IvJumpMinutes, 1, 60),
        OiSurgePercent = Clamp(OiSurgePercent, 5, 1000, Default.OiSurgePercent),
        OiSurgeSidePercent = Clamp(OiSurgeSidePercent, 0.1, 100, Default.OiSurgeSidePercent),
        OiSurgeMinutes = Math.Clamp(OiSurgeMinutes, 3, 120),
        OiSurgeStrikes = Math.Clamp(OiSurgeStrikes, 1, 30),
        RecorderStallMinutes = Math.Clamp(RecorderStallMinutes, 2, 60),
        Underlyings = (Underlyings ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList(),
    };

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
