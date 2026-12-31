using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlgoTrading.Api.Controllers;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// What the gateway's <c>server</c> answer reads off the desk's own machine: the OS, CPU, memory, disk, uptime and load
/// (/proc, /etc/os-release), the desk's systemd services, the commit the desk deployed and the one the API was built
/// from, and the Drive archive's manifest.
/// </summary>
/// <remarks>
/// <para>
/// Every read is a small file or one <c>systemctl show</c>, and each fails on its own: a part that cannot be read comes
/// back null with the reason, never a guess and never an exception for the whole answer. Linux is the desk's OS; on a
/// Mac or Windows the /proc parts and the services are simply not readable.
/// </para>
/// <para>
/// Names and figures only. Nothing here reads the environment, the settings, the network interfaces or the machine's
/// name, and of the deploy record it takes the commit, its subject, the outcome and the summary, never the machine
/// field (a hostname) or the steps.
/// </para>
/// </remarks>
public sealed class DeskHost(string contentRoot, IReadOnlyList<string> stateDirectories, ILogger<DeskHost> logger)
{
    /// <summary>The desk's systemd units, as scripts/aws/bootstrap.sh, install-sentinel.sh, install-tunnel.sh and the pager's unit file name them.</summary>
    public static readonly IReadOnlyList<(string Unit, string What)> Units =
    [
        ("algotrading-desk", "the desk supervisor (scripts/desk.sh): keeps the API up, deploys, runs the morning and evening jobs"),
        ("algotrading-sentinel", "Sentinel, the watchman: checks the desk and reports to Telegram"),
        ("cloudflared", "the Cloudflare tunnel that carries the public site to the API"),
        ("openfno-pager", "the pager: pages the owner when the live desk is in serious trouble"),
    ];

    /// <summary>The file desk.sh records the commit it last deployed in, once its API build passed.</summary>
    public const string DeployedShaFile = "deployed-sha";

    private static readonly TimeSpan SystemctlTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The commit this running API was built from, stamped into it by the build; null for a build made outside a repository.</summary>
    public static string? ApiCommit { get; } =
        DeskHostText.BuildCommit(typeof(DeskHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public async Task<DeskHostFacts> ReadAsync(CancellationToken cancellationToken)
    {
        bool proc = File.Exists("/proc/meminfo");
        var (units, unitsWhy) = await ReadUnitsAsync(cancellationToken);
        var (archive, archiveWhy) = ReadArchive();

        return new DeskHostFacts(
            Proc: proc,
            Os: new OsFacts(
                DeskHostText.OsName(OperatingSystem.IsLinux() ? TryRead("/etc/os-release") : null) ?? RuntimeInformation.OSDescription,
                // The kernel's own release file: the runtime's OS description is the distribution's name on current .NET.
                OperatingSystem.IsLinux() ? DeskHostText.Kernel(TryRead("/proc/sys/kernel/osrelease")) : null,
                RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()),
            Cpu: new CpuFacts(Environment.ProcessorCount, proc ? DeskHostText.CpuModel(TryRead("/proc/cpuinfo")) : null),
            Memory: proc ? ProcText.ParseMemInfo(TryRead("/proc/meminfo")) : null,
            Disk: ReadDisk(),
            UptimeSeconds: proc ? ProcText.ParseUptimeSeconds(TryRead("/proc/uptime")) : null,
            Load: proc ? ProcText.ParseLoadAverage(TryRead("/proc/loadavg")) : null,
            Units: units,
            UnitsWhy: unitsWhy,
            Deploy: ReadDeploy(),
            ApiCommit: ApiCommit,
            ApiStartedUtc: BackendController.StartedUtc,
            Runtime: RuntimeInformation.FrameworkDescription,
            Archive: archive,
            ArchiveWhy: archiveWhy);
    }

    private DiskFacts? ReadDisk()
    {
        try
        {
            var drive = new DriveInfo("/");
            if (!drive.IsReady) return null;
            long used = drive.TotalSize - drive.TotalFreeSpace;
            return new DiskFacts(drive.TotalSize, used, drive.AvailableFreeSpace,
                ProcText.DiskUsedPercent(drive.TotalSize, drive.TotalFreeSpace, drive.AvailableFreeSpace));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogDebug(ex, "Could not read the root filesystem's size.");
            return null;
        }
    }

    /// <summary>
    /// The desk's units' states from one <c>systemctl show</c>: a read any user may make, over systemd's own bus, with
    /// no privilege. Only where systemd is the init and visible (sd_booted's test: /run/systemd/system exists): not on
    /// a Mac or Windows, and not in a container, where a guess would be all there was.
    /// </summary>
    private async Task<(IReadOnlyList<UnitFacts>? Units, string? Why)> ReadUnitsAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/run/systemd/system"))
            return (null, "not readable: systemd is not visible to the API on this machine");

        var start = new ProcessStartInfo("systemctl")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in new[] { "show", "--no-pager", "--property=Id,LoadState,ActiveState,SubState" }) start.ArgumentList.Add(arg);
        foreach (var (unit, _) in Units) start.ArgumentList.Add(unit + ".service");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SystemctlTimeout);
        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is null) return (null, "not readable: systemctl could not be started");
            // Both pipes are drained while it runs, so a long error message cannot block it on a full pipe.
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0) return (null, $"not readable: systemctl answered exit code {process.ExitCode}");

            var states = DeskHostText.UnitStates(output.Result);
            var units = Units.Select(u => new UnitFacts(u.Unit, u.What, states.GetValueOrDefault(u.Unit + ".service") ?? "not readable")).ToList();
            return (units, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"not readable: systemctl did not answer within {SystemctlTimeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            logger.LogDebug(ex, "systemctl show failed.");
            return (null, "not readable: systemctl could not be run");
        }
        finally
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* exited meanwhile */ }
            }

            process?.Dispose();
        }
    }

    /// <summary>
    /// The commit desk.sh last deployed (its state file, written once the deploy's API build passed) and, from the deploy
    /// history the Deployments page reads, that deploy's time, outcome and summary. A machine with only the history (the
    /// Windows deploy) gives its newest deploy; one with neither, null.
    /// </summary>
    public DeployFacts? ReadDeploy()
    {
        string? shaFile = DeskState.Find(DeployedShaFile, stateDirectories);
        string? sha = shaFile is null ? null : DeskHostText.DeployedSha(TryRead(shaFile));
        string? historyFile = DeployController.FindHistoryFile(contentRoot, out _);
        var record = historyFile is null ? null : DeskHostText.DeployRecord(TryRead(historyFile), sha);

        if (sha is null && record is null) return null;
        DateTime? recordedUtc = sha is null ? null : File.GetLastWriteTimeUtc(shaFile!);
        return new DeployFacts(
            Commit: DeskHostText.Short(sha ?? record!.Commit),
            DeployedUtc: record?.FinishedUtc ?? recordedUtc,
            Subject: record?.Subject,
            Outcome: record?.Outcome,
            Summary: record?.Summary);
    }

    private (ArchiveFacts? Archive, string? Why) ReadArchive()
    {
        if (DeskState.Find(ArchiveManifest.FileName, stateDirectories) is not { } path)
            return (null, "not found: no archive manifest where the desk keeps its state");

        try
        {
            return (new ArchiveFacts(ArchiveManifest.ReadFile(path), File.GetLastWriteTimeUtc(path)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read the archive manifest.");
            return (null, "not readable: the archive manifest could not be read");
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Everything <see cref="DeskHost"/> read; null where a part could not be read, with the reason beside it where there is one.</summary>
public sealed record DeskHostFacts(
    bool Proc,
    OsFacts Os,
    CpuFacts Cpu,
    ProcText.MemorySnapshot? Memory,
    DiskFacts? Disk,
    double? UptimeSeconds,
    ProcText.LoadAverage? Load,
    IReadOnlyList<UnitFacts>? Units,
    string? UnitsWhy,
    DeployFacts? Deploy,
    string? ApiCommit,
    DateTime ApiStartedUtc,
    string Runtime,
    ArchiveFacts? Archive,
    string? ArchiveWhy);

public sealed record OsFacts(string Name, string? Kernel, string Architecture);

public sealed record CpuFacts(int Cores, string? Model);

public sealed record DiskFacts(long TotalBytes, long UsedBytes, long FreeBytes, double? UsedPercent);

public sealed record UnitFacts(string Unit, string What, string State);

public sealed record DeployFacts(string Commit, DateTime? DeployedUtc, string? Subject, string? Outcome, string? Summary);

public sealed record ArchiveFacts(ArchiveManifest.Summary Summary, DateTime ManifestUpdatedUtc);

/// <summary>
/// The text <see cref="DeskHost"/> reads, parsed. Pure, so each can be tested with what a real machine writes; anything
/// that is not in the expected shape is null, not a guess.
/// </summary>
public static partial class DeskHostText
{
    /// <summary>/etc/os-release's PRETTY_NAME ("Ubuntu 24.04.1 LTS"); null when there is none.</summary>
    public static string? OsName(string? osRelease)
    {
        foreach (var line in (osRelease ?? string.Empty).Split('\n'))
        {
            if (!line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal)) continue;
            string value = line["PRETTY_NAME=".Length..].Trim().Trim('"', '\'').Trim();
            return value.Length == 0 ? null : DataGatewayFormat.Text(value, 80);
        }

        return null;
    }

    /// <summary>/proc/sys/kernel/osrelease ("6.8.0-1017-azure"): its first line when it looks like a kernel release; null otherwise.</summary>
    public static string? Kernel(string? osRelease)
    {
        string first = (osRelease ?? string.Empty).Split('\n')[0].Trim();
        return KernelRelease().IsMatch(first) ? first : null;
    }

    /// <summary>
    /// /proc/cpuinfo's first "model name" ("Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz"); null when it names none,
    /// as on most ARM servers, which list part numbers instead.
    /// </summary>
    public static string? CpuModel(string? cpuInfo)
    {
        foreach (var line in (cpuInfo ?? string.Empty).Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || line[..colon].Trim() != "model name") continue;
            string value = line[(colon + 1)..].Trim();
            return value.Length == 0 ? null : DataGatewayFormat.Text(Spaces().Replace(value, " "), 100);
        }

        return null;
    }

    /// <summary>
    /// Each unit's state from <c>systemctl show --property=Id,LoadState,ActiveState,SubState</c>, keyed by its Id:
    /// blocks of key=value lines, one per unit, separated by a blank line, its properties in systemd's own order.
    /// </summary>
    public static Dictionary<string, string> UnitStates(string output)
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var block in output.Replace("\r\n", "\n").Split("\n\n"))
        {
            var properties = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in block.Split('\n'))
            {
                int equals = line.IndexOf('=');
                if (equals > 0) properties[line[..equals]] = line[(equals + 1)..].Trim();
            }

            if (properties.TryGetValue("Id", out var id) && id.Length > 0) states[id] = UnitState(properties);
        }

        return states;
    }

    /// <summary>"active (running)", "failed", "activating (auto-restart)", "inactive (dead)", or "not installed".</summary>
    private static string UnitState(IReadOnlyDictionary<string, string> p)
    {
        string load = p.GetValueOrDefault("LoadState") ?? string.Empty;
        string active = p.GetValueOrDefault("ActiveState") ?? string.Empty;
        string sub = p.GetValueOrDefault("SubState") ?? string.Empty;
        if (load == "not-found") return "not installed";
        if (load == "masked") return "masked (cannot be started)";
        if (active.Length == 0) return "not readable";
        return sub.Length == 0 || sub == active ? active : $"{active} ({sub})";
    }

    /// <summary>The commit in desk.sh's deployed-sha file: its first line when that is a full commit id; null otherwise.</summary>
    public static string? DeployedSha(string? text)
    {
        string first = (text ?? string.Empty).Split('\n')[0].Trim();
        return FullCommit().IsMatch(first) ? first.ToLowerInvariant() : null;
    }

    /// <summary>
    /// The commit after the '+' the .NET SDK adds to the informational version from the repository it built
    /// ("1.0.0+ddd4a600…"), shortened; null for a build made outside a repository.
    /// </summary>
    public static string? BuildCommit(string? informationalVersion)
    {
        int plus = informationalVersion?.IndexOf('+') ?? -1;
        if (plus < 0) return null;
        string commit = informationalVersion![(plus + 1)..].Trim();
        return ShortCommit().IsMatch(commit) ? Short(commit) : null;
    }

    /// <summary>A commit shortened as the repository's own log shows it (8 characters).</summary>
    public static string Short(string commit) => commit.Length <= 8 ? commit : commit[..8];

    /// <summary>One deploy, as data/deploy-history.json records it: only the fields the gateway passes on.</summary>
    public sealed record Deploy(string Commit, DateTime? FinishedUtc, string? Outcome, string? Summary, string? Subject);

    /// <summary>
    /// The deploy that put <paramref name="sha"/> out, from data/deploy-history.json (newest first): the newest record
    /// whose <c>toCommit</c> it starts with and that was not skipped (a deferred deploy names the commit it waits for).
    /// Without a sha, the newest that went out ("ok"). Null when there is none or the file is not that shape.
    /// </summary>
    public static Deploy? DeployRecord(string? json, string? sha)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var records = doc.RootElement.ValueKind switch
            {
                JsonValueKind.Array => doc.RootElement.EnumerateArray().ToList(),
                JsonValueKind.Object => [doc.RootElement],
                _ => [],
            };

            foreach (var record in records.Where(r => r.ValueKind == JsonValueKind.Object))
            {
                string? to = Text(record, "toCommit");
                string? outcome = Text(record, "outcome");
                if (to is null || !ShortCommit().IsMatch(to)) continue;
                bool matches = sha is null
                    ? outcome == "ok"
                    : outcome != "skipped" && sha.StartsWith(to, StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;

                DateTime? finished = DateTime.TryParse(Text(record, "finishedUtc"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;
                return new Deploy(to.ToLowerInvariant(), finished, outcome, DataGatewayFormat.Text(Text(record, "summary"), 200), Subject(record, to));
            }
        }
        catch (JsonException)
        {
            // Rewritten whole by deploy-record.py: a read landing mid-write sees a cut-off document. Not known this time.
        }

        return null;
    }

    /// <summary>The subject of <paramref name="commit"/> in the record's "commits" (git log --oneline lines).</summary>
    private static string? Subject(JsonElement record, string commit)
    {
        if (!record.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array) return null;
        foreach (var line in commits.EnumerateArray())
        {
            string text = line.ValueKind == JsonValueKind.String ? line.GetString() ?? string.Empty : string.Empty;
            int space = text.IndexOf(' ');
            if (space > 0 && text[..space].StartsWith(commit, StringComparison.OrdinalIgnoreCase))
                return DataGatewayFormat.Text(text[(space + 1)..], 120);
        }

        return null;
    }

    private static string? Text(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex("^[0-9a-fA-F]{40}([0-9a-fA-F]{24})?$")]
    private static partial Regex FullCommit();

    [GeneratedRegex("^[0-9a-fA-F]{7,64}$")]
    private static partial Regex ShortCommit();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("^[0-9][0-9A-Za-z._+~-]{0,63}$")]
    private static partial Regex KernelRelease();
}
