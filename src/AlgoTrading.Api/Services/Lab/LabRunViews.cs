// src/AlgoTrading.Api/Services/Lab/LabRunViews.cs
using System.Globalization;
using System.Text.Json;
using AlgoTrading.Contracts.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>
/// What the console reads about lab runs: the list, one run, and the newest run of each saved strategy.
/// </summary>
/// <remarks>
/// A report holds every trade and runs to megabytes. The list never loads one: a completed run's net and trade
/// count are read inside the database from its jsonb (<c>summary.net</c>, <c>summary.trades</c>).
/// </remarks>
public sealed class LabRunViews
{
    /// <summary>Runs in the list, newest first.</summary>
    public const int ListLimit = 200;

    private readonly TradingDbContext _db;

    public LabRunViews(TradingDbContext db)
    {
        _db = db;
    }

    /// <summary>The newest runs, without their reports.</summary>
    public async Task<List<LabRunListItem>> ListAsync(CancellationToken cancellationToken)
    {
        var rows = await _db.LabRuns.AsNoTracking()
            .OrderByDescending(x => x.Id)
            .Take(ListLimit)
            .Select(x => new
            {
                x.Id, x.StrategyId, x.Name, x.SpecJson, x.FromDate, x.ToDate, x.Status, x.Progress, x.CreatedUtc
            })
            .ToListAsync(cancellationToken);

        var summaries = await ReadSummariesAsync(
            rows.Where(r => r.Status == LabRunStatus.Completed).Select(r => r.Id).ToArray(), cancellationToken);

        return rows.Select(r =>
        {
            summaries.TryGetValue(r.Id, out var summary);
            return new LabRunListItem
            {
                Id = r.Id,
                StrategyId = r.StrategyId,
                Name = r.Name,
                Underlying = UnderlyingOf(r.SpecJson),
                From = r.FromDate,
                To = r.ToDate,
                Status = r.Status,
                Progress = r.Progress,
                Net = summary?.Net,
                Trades = summary?.Trades,
                CreatedUtc = r.CreatedUtc,
            };
        }).ToList();
    }

    /// <summary>One run with its spec and, once completed, its report; null when there is no such run.</summary>
    public async Task<LabRunResponse?> GetAsync(long runId, CancellationToken cancellationToken)
    {
        var run = await _db.LabRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == runId, cancellationToken);
        if (run is null) return null;

        return new LabRunResponse
        {
            Id = run.Id,
            StrategyId = run.StrategyId,
            Name = run.Name,
            Spec = ParseJson(run.SpecJson) ?? EmptyObject(),
            From = run.FromDate,
            To = run.ToDate,
            Status = run.Status,
            Progress = run.Progress,
            Message = run.Message,
            Error = run.Error,
            Result = ParseJson(run.ResultJson),
            CreatedUtc = run.CreatedUtc,
            StartedUtc = run.StartedUtc,
            CompletedUtc = run.CompletedUtc,
        };
    }

    /// <summary>The newest run of each of <paramref name="strategyIds"/> that has one.</summary>
    public async Task<Dictionary<long, LabLastRun>> LastRunsAsync(IReadOnlyCollection<long> strategyIds, CancellationToken cancellationToken)
    {
        if (strategyIds.Count == 0) return new Dictionary<long, LabLastRun>();
        var ids = strategyIds.ToArray();

        var newestIds = await _db.LabRuns.AsNoTracking()
            .Where(x => x.StrategyId != null && ids.Contains(x.StrategyId.Value))
            .GroupBy(x => x.StrategyId!.Value)
            .Select(g => g.Max(x => x.Id))
            .ToListAsync(cancellationToken);

        var rows = await _db.LabRuns.AsNoTracking()
            .Where(x => newestIds.Contains(x.Id))
            .Select(x => new { x.Id, x.StrategyId, x.Status, x.CreatedUtc })
            .ToListAsync(cancellationToken);

        var summaries = await ReadSummariesAsync(
            rows.Where(r => r.Status == LabRunStatus.Completed).Select(r => r.Id).ToArray(), cancellationToken);

        return rows.ToDictionary(r => r.StrategyId!.Value, r =>
        {
            summaries.TryGetValue(r.Id, out var summary);
            return new LabLastRun
            {
                Id = r.Id,
                Status = r.Status,
                Net = summary?.Net,
                Trades = summary?.Trades,
                CreatedUtc = r.CreatedUtc,
            };
        });
    }

    /// <summary>A completed run's headline numbers.</summary>
    public sealed record Summary(decimal? Net, int? Trades);

    /// <summary>summary.net and summary.trades of each run, read without loading the reports.</summary>
    private async Task<Dictionary<long, Summary>> ReadSummariesAsync(long[] runIds, CancellationToken cancellationToken)
    {
        if (runIds.Length == 0) return new Dictionary<long, Summary>();

        if (_db.Database.IsNpgsql())
        {
            var rows = await _db.Database.SqlQuery<SummaryRow>(
                $"""
                SELECT "Id",
                       "ResultJson" -> 'summary' ->> 'net' AS "Net",
                       "ResultJson" -> 'summary' ->> 'trades' AS "Trades"
                FROM lab_runs
                WHERE "Id" = ANY({runIds})
                """).ToListAsync(cancellationToken);
            return rows.ToDictionary(r => r.Id, r => new Summary(ParseDecimal(r.Net), ParseInt(r.Trades)));
        }

        // The in-memory provider the unit tests use: the same two numbers, read from the whole report.
        var reports = await _db.LabRuns.AsNoTracking()
            .Where(x => runIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ResultJson })
            .ToListAsync(cancellationToken);
        return reports.ToDictionary(r => r.Id, r => ReadSummary(r.ResultJson));
    }

    /// <summary>summary.net and summary.trades of a report; null for any that is missing or not a number.</summary>
    public static Summary ReadSummary(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return new Summary(null, null);
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("summary", out var summary)
                || summary.ValueKind != JsonValueKind.Object)
                return new Summary(null, null);

            return new Summary(
                ParseDecimal(TextOf(summary, "net")),
                ParseInt(TextOf(summary, "trades")));
        }
        catch (JsonException)
        {
            return new Summary(null, null);
        }
    }

    /// <summary>What <c>-&gt;&gt;</c> gives for a member: a number's or a string's text, else null.</summary>
    private static string? TextOf(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null,
        };
    }

    internal static decimal? ParseDecimal(string? text)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    internal static int? ParseInt(string? text)
        => ParseDecimal(text) is { } value && value is >= int.MinValue and <= int.MaxValue ? (int)Math.Round(value) : null;

    /// <summary>The spec's underlying, upper-cased; null when it has none.</summary>
    public static string? UnderlyingOf(string? specJson)
    {
        if (string.IsNullOrWhiteSpace(specJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(specJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("underlying", out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim().ToUpperInvariant()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static JsonElement? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    /// <summary>One row of the summary query (unmapped).</summary>
    public sealed class SummaryRow
    {
        public long Id { get; set; }
        public string? Net { get; set; }
        public string? Trades { get; set; }
    }
}
