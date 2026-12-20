using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using AlgoTrading.Application.Providers;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/server</c>: the desk server's health and configuration in one answer: its OS, CPU, memory, disk,
/// uptime and load; the desk's services; the deployed commit and the one the API was built from; the database's size
/// and largest tables; the live feeds' heartbeats; and the last archive to Drive.
/// </summary>
/// <remarks>
/// <para>
/// Each part is read on its own (<see cref="DeskHost"/> for the machine) and one that cannot be read says why in its
/// place ("not readable: …") instead of failing the answer. The database parts run in the call's read-only,
/// time-limited transaction like every gateway query: the feeds first, then the sizes, since a statement PostgreSQL
/// stops at the timeout ends the transaction for whatever would come after it.
/// </para>
/// <para>
/// Names and figures only: no address, hostname, setting, connection string or credential is read for it. Containers
/// are not listed: seeing them takes the Docker socket, which is root on the host in all but name, and the API is not
/// given it. The database answering is itself the database container's health.
/// </para>
/// </remarks>
public sealed class GatewayServer(TradingDbContext db, DeskHost host, IMemoryCache cache)
{
    /// <summary>Tables listed by size.</summary>
    public const int LargestTables = 10;

    /// <summary>A feed whose last heartbeat is older than this is left out: it has not run this week.</summary>
    public static readonly TimeSpan FeedWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// How long the database's sizes are reused. They change slowly, and pg_database_size stats every file of the
    /// database, so a model asking twice in a row costs the live desk nothing more.
    /// </summary>
    public static readonly TimeSpan SizesCacheFor = TimeSpan.FromMinutes(1);

    private const string SizesCacheKey = "data-gateway:server-sizes";
    private const string NoProc = "not readable: no /proc on this machine";
    private const decimal BytesPerGb = 1024m * 1024m * 1024m;

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only();
        var now = query.NowUtc;
        var facts = await host.ReadAsync(cancellationToken);
        object feeds = await FeedsAsync(now, cancellationToken);
        object database = await DatabaseAsync(cancellationToken);

        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["server"] = "the OpenFNO desk server",
            ["os"] = facts.Os,
            ["cpu"] = new { cores = facts.Cpu.Cores, model = facts.Cpu.Model ?? (facts.Proc ? "not named in /proc/cpuinfo" : NoProc) },
            ["memory"] = facts.Memory is { } m
                ? new
                {
                    totalGb = Gb(m.TotalBytes), usedGb = Gb(m.UsedBytes), availableGb = Gb(m.AvailableBytes), usedPercent = Percent((decimal)m.UsedPercent),
                    swapTotalGb = Gb(m.SwapTotalBytes), swapUsedGb = Gb(m.SwapUsedBytes),
                }
                : facts.Proc ? "not readable" : NoProc,
            ["disk"] = facts.Disk is { } d
                ? new { mount = "/", totalGb = Gb(d.TotalBytes), usedGb = Gb(d.UsedBytes), freeGb = Gb(d.FreeBytes), usedPercent = d.UsedPercent is double p ? Percent((decimal)p) : null }
                : "not readable",
            ["uptime"] = facts.UptimeSeconds is double up
                ? new { bootedIst = Ist(now.AddSeconds(-up)), upFor = Span(TimeSpan.FromSeconds(up)) }
                : facts.Proc ? "not readable" : NoProc,
            ["load"] = facts.Load is { } l
                ? new { oneMinute = Ratio((decimal)l.One), fiveMinutes = Ratio((decimal)l.Five), fifteenMinutes = Ratio((decimal)l.Fifteen) }
                : facts.Proc ? "not readable" : NoProc,
            ["services"] = facts.Units is { } units
                ? units.Select(u => new { unit = u.Unit, what = u.What, state = u.State }).ToList()
                : facts.UnitsWhy ?? "not readable",
            ["api"] = new { builtFromCommit = facts.ApiCommit ?? "not known: built outside a repository", startedIst = Ist(facts.ApiStartedUtc), runtime = facts.Runtime },
            ["deploy"] = facts.Deploy is { } dep
                ? new { commit = dep.Commit, subject = dep.Subject, deployedIst = Ist(dep.DeployedUtc), outcome = dep.Outcome, summary = dep.Summary }
                : "not known: this machine keeps no deploy record (scripts/desk.sh keeps one where the desk keeps its state)",
            ["database"] = database,
            ["feeds"] = feeds,
            ["archive"] = facts.Archive is { } archive ? Archive(archive) : facts.ArchiveWhy ?? "not readable",
        };

        return new DataGatewayAnswer
        {
            Dataset = "server",
            AsOfIst = Ist(now),
            Source = "the desk server itself, read now: /proc and /etc/os-release, systemd's unit states, the API process, the desk's deploy and archive records, " +
                     $"the feeds' heartbeats and PostgreSQL's catalog (sizes at most {SizesCacheFor.TotalMinutes:0} minute old)",
            Query = new { },
            Rows = data.Count,
            Note = "Sizes are GB of 1024³ bytes, as df -h counts. A part that says \"not readable\" could not be read by the API on this machine " +
                   "(no /proc, systemd not visible); that says nothing about the part itself. A feed is running when its status is Running and its " +
                   $"last heartbeat is at most {ProviderUsageRules.HeartbeatFreshness.TotalSeconds:0} s old, as the Providers page judges it. " +
                   "deploy is the commit the desk last deployed; api.builtFromCommit is the one the running API was built from (older when only scripts changed since). " +
                   "Containers are not listed: seeing them needs the Docker socket, which the API is not given.",
            Data = data,
        };
    }

    // ------------------------------------------------------------------ the feeds

    /// <summary>Each feed's own heartbeat (live_ingestor_statuses) from the last week, newest first.</summary>
    private async Task<object> FeedsAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        try
        {
            var since = nowUtc - FeedWindow;
            var beats = await db.LiveIngestorStatuses.AsNoTracking()
                .Where(s => s.LastHeartbeatUtc >= since)
                .OrderByDescending(s => s.LastHeartbeatUtc)
                .Take(10)
                .Select(s => new { s.SourceName, s.Status, s.LastHeartbeatUtc, s.CurrentSubscribedSymbolsJson, s.LastError })
                .ToListAsync(cancellationToken);
            if (beats.Count == 0) return $"none: no feed has written a heartbeat in the last {FeedWindow.TotalDays:0} days";

            return beats.Select(b =>
            {
                var last = DateTime.SpecifyKind(b.LastHeartbeatUtc, DateTimeKind.Utc);
                bool replay = ProviderUsageRules.IsRecapSourceName(b.SourceName);
                var beat = new UsageHeartbeat(b.SourceName, b.Status, last, Symbols(b.CurrentSubscribedSymbolsJson), replay, null);
                return new
                {
                    source = b.SourceName,
                    status = b.Status,
                    running = ProviderUsageRules.HeartbeatHealthy(beat, nowUtc),
                    lastHeartbeatIst = Ist(last),
                    heartbeatAgeSeconds = (long)Math.Max(0, (nowUtc - last).TotalSeconds),
                    symbols = beat.SubscribedCount,
                    replay = replay ? true : (bool?)null,
                    // The text stays on the desk: a feed's error can quote a URL or an address. Ask trading_desk for it.
                    reportsAnError = string.IsNullOrWhiteSpace(b.LastError) ? (bool?)null : true,
                };
            }).ToList();
        }
        catch (Exception ex) when (Unreadable(ex, cancellationToken))
        {
            return Why(ex);
        }
    }

    internal static int Symbols(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json)?.Count ?? 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------ the database

    private sealed class SizeRow
    {
        public string Version { get; set; } = string.Empty;

        public string? Timescale { get; set; }

        public long Bytes { get; set; }
    }

    private sealed class TableRow
    {
        public string Name { get; set; } = string.Empty;

        public long? Bytes { get; set; }

        public bool IsHypertable { get; set; }
    }

    /// <summary>PostgreSQL's version, the database's size and its largest tables; catalog reads only.</summary>
    private async Task<object> DatabaseAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql()) return "not readable: the database here is not PostgreSQL";
        if (cache.TryGetValue(SizesCacheKey, out object? kept) && kept is not null) return kept;

        try
        {
            var size = (await db.Database.SqlQueryRaw<SizeRow>("""
                SELECT current_setting('server_version') AS "Version",
                       (SELECT extversion FROM pg_extension WHERE extname = 'timescaledb') AS "Timescale",
                       pg_database_size(current_database()) AS "Bytes"
                """).ToListAsync(cancellationToken)).Single();
            var tables = await db.Database.SqlQueryRaw<TableRow>(TableSizes.LargestSql(size.Timescale is not null, LargestTables))
                .ToListAsync(cancellationToken);

            object answer = new
            {
                engine = size.Timescale is { } ts ? $"PostgreSQL {size.Version} with TimescaleDB {ts}" : $"PostgreSQL {size.Version}",
                sizeGb = Gb(size.Bytes),
                largestTables = tables.Select(t => new { table = t.Name, sizeGb = Gb(t.Bytes ?? 0), hypertable = t.IsHypertable ? true : (bool?)null }).ToList(),
            };
            cache.Set(SizesCacheKey, answer, SizesCacheFor);
            return answer;
        }
        catch (Exception ex) when (Unreadable(ex, cancellationToken))
        {
            return Why(ex);
        }
    }

    /// <summary>
    /// A database read that failed or ran out of time: PostgreSQL's or Npgsql's own errors. Never the caller going away,
    /// which ends the call, and never a bug of ours, which should fail loudly rather than read as "not readable".
    /// </summary>
    private static bool Unreadable(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && ex is DbException or TimeoutException;

    private static string Why(Exception ex) => DataGatewayReadScope.IsTimeout(ex)
        ? "not readable: the query took longer than the gateway allows"
        : "not readable: the database did not answer";

    // ------------------------------------------------------------------ the archive

    private static object Archive(ArchiveFacts archive)
    {
        var tables = archive.Summary.Tables;
        var last = tables.Max(t => t.LastArchivedUtc);
        return new
        {
            lastArchivedIst = Ist(last),
            manifestUpdatedIst = Ist(archive.ManifestUpdatedUtc),
            unverifiedDays = archive.Summary.UnverifiedDays,
            tables = tables.Select(t => new { table = t.Table, lastVerifiedDay = t.LastVerifiedDay, lastArchivedIst = Ist(t.LastArchivedUtc), unverifiedDays = t.UnverifiedDays }).ToList(),
            note = "The market data's days, archived to Drive and verified each morning. The daily database dump to Drive keeps no record on the server beyond its log.",
        };
    }

    // ------------------------------------------------------------------ formats

    private static decimal Gb(long bytes) => Math.Round(bytes / BytesPerGb, 2, MidpointRounding.AwayFromZero);

    /// <summary>"3 days 4 hours", "5 hours 12 minutes", "12 minutes".</summary>
    internal static string Span(TimeSpan span)
    {
        static string Unit(int n, string unit) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? unit : unit + "s");
        if (span.TotalDays >= 1) return $"{Unit((int)span.TotalDays, "day")} {Unit(span.Hours, "hour")}";
        if (span.TotalHours >= 1) return $"{Unit(span.Hours, "hour")} {Unit(span.Minutes, "minute")}";
        return Unit(Math.Max(0, span.Minutes), "minute");
    }
}
