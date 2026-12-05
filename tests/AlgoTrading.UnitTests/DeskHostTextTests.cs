using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.DataGateway;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// What the data gateway's server answer reads off the machine, parsed: systemctl's unit states, the OS and CPU names,
/// the commit desk.sh deployed and the one the API was built from, the deploy history, and the largest-tables SQL.
/// </summary>
/// <remarks>
/// The systemctl, os-release and cpuinfo samples are in the shape Ubuntu 24.04 writes them; the second systemctl block's
/// properties are shuffled on purpose, since systemd lists them in its own order, not the order asked.
/// </remarks>
public class DeskHostTextTests
{
    [Theory]
    [InlineData("6.8.0-1017-azure\n", "6.8.0-1017-azure")]
    [InlineData("7.0.0-1018-gcp", "7.0.0-1018-gcp")]
    [InlineData("6.1.0-rpi7-rpi-v8+\n", "6.1.0-rpi7-rpi-v8+")]
    [InlineData("Ubuntu 24.04.5 LTS", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Kernel_is_the_release_line_or_nothing(string? file, string? expected) =>
        Assert.Equal(expected, DeskHostText.Kernel(file));

    private const string SystemctlShow = """
        Id=algotrading-desk.service
        LoadState=loaded
        ActiveState=active
        SubState=running

        ActiveState=activating
        SubState=auto-restart
        Id=algotrading-sentinel.service
        LoadState=loaded

        Id=cloudflared.service
        LoadState=loaded
        ActiveState=failed
        SubState=failed

        Id=openfno-pager.service
        LoadState=not-found
        ActiveState=inactive
        SubState=dead

        """;

    [Fact]
    public void Each_unit_s_state_is_read_from_its_own_block_whatever_the_order_of_its_properties()
    {
        var states = DeskHostText.UnitStates(SystemctlShow);

        Assert.Equal("active (running)", states["algotrading-desk.service"]);
        Assert.Equal("activating (auto-restart)", states["algotrading-sentinel.service"]);
        Assert.Equal("failed", states["cloudflared.service"]);
        Assert.Equal("not installed", states["openfno-pager.service"]);
        Assert.Empty(DeskHostText.UnitStates(string.Empty));
        Assert.Equal("masked (cannot be started)", DeskHostText.UnitStates("Id=x.service\nLoadState=masked\nActiveState=inactive\nSubState=dead")["x.service"]);
    }

    [Fact]
    public void The_desk_s_units_are_the_ones_its_scripts_install()
    {
        Assert.Equal(["algotrading-desk", "algotrading-sentinel", "cloudflared", "openfno-pager"], DeskHost.Units.Select(u => u.Unit));
    }

    [Fact]
    public void The_os_is_os_release_s_pretty_name_and_the_cpu_is_cpuinfo_s_model_name()
    {
        const string osRelease = """
            PRETTY_NAME="Ubuntu 24.04.1 LTS"
            NAME="Ubuntu"
            VERSION_ID="24.04"
            VERSION="24.04.1 LTS (Noble Numbat)"
            ID=ubuntu
            """;
        Assert.Equal("Ubuntu 24.04.1 LTS", DeskHostText.OsName(osRelease));
        Assert.Null(DeskHostText.OsName("NAME=\"Ubuntu\"\n"));
        Assert.Null(DeskHostText.OsName(null));

        const string x86 = """
            processor	: 0
            vendor_id	: GenuineIntel
            cpu family	: 6
            model		: 106
            model name	: Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz
            stepping	: 6
            """;
        Assert.Equal("Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz", DeskHostText.CpuModel(x86));

        // An ARM server lists its implementer and part numbers, no name: none is made up.
        const string arm = """
            processor	: 0
            BogoMIPS	: 2000.00
            Features	: fp asimd evtstrm aes pmull sha1 sha2 crc32 atomics
            CPU implementer	: 0x41
            CPU part	: 0xd4f
            """;
        Assert.Null(DeskHostText.CpuModel(arm));
    }

    [Fact]
    public void The_deployed_commit_is_a_full_commit_id_or_nothing()
    {
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", DeskHostText.DeployedSha("0123456789ABCDEF0123456789abcdef01234567\n"));
        Assert.Null(DeskHostText.DeployedSha("nonsense\n"));
        Assert.Null(DeskHostText.DeployedSha("01234567\n"));
        Assert.Null(DeskHostText.DeployedSha(null));
    }

    [Theory]
    [InlineData("1.0.0+ddd4a6005c0d4090ef2c7cc5a9d7e8006ebaa62c", "ddd4a600")]
    [InlineData("1.0.0", null)]
    [InlineData("1.0.0+local-build", null)]
    [InlineData(null, null)]
    public void The_api_s_commit_is_the_one_the_sdk_stamped_into_its_version(string? informationalVersion, string? commit) =>
        Assert.Equal(commit, DeskHostText.BuildCommit(informationalVersion));

    private const string History = """
        [
          { "finishedUtc": "2026-12-03T04:00:05Z", "outcome": "skipped", "summary": "Deferred: the session is open", "toCommit": "fedcba98",
            "commits": ["fedcba98 Something newer"], "machine": "desk-host-example" },
          { "finishedUtc": "2026-12-02T18:04:30Z", "outcome": "ok", "summary": "API rebuilt and restarted", "toCommit": "01234567",
            "commits": ["01234567 Data gateway: the desk server's health", "aaaaaaa2 An older one"], "machine": "desk-host-example" },
          { "finishedUtc": "2026-12-01T18:00:00Z", "outcome": "ok", "summary": "nothing to rebuild", "toCommit": "aaaaaaa2", "commits": [] }
        ]
        """;

    [Fact]
    public void The_deploy_is_the_newest_record_that_put_the_commit_out_and_never_a_deferred_one()
    {
        var deploy = DeskHostText.DeployRecord(History, "0123456789abcdef0123456789abcdef01234567")!;
        Assert.Equal(("01234567", new DateTime(2026, 12, 2, 18, 4, 30, DateTimeKind.Utc), "ok", "API rebuilt and restarted", "Data gateway: the desk server's health"),
            (deploy.Commit, deploy.FinishedUtc!.Value, deploy.Outcome, deploy.Summary, deploy.Subject));
        Assert.Equal(DateTimeKind.Utc, deploy.FinishedUtc.Value.Kind);

        // The deferred commit is not what runs.
        Assert.Null(DeskHostText.DeployRecord(History, "fedcba98fedcba98fedcba98fedcba98fedcba98"));
        // Without desk.sh's own record (the Windows deploy), the newest that went out.
        Assert.Equal("01234567", DeskHostText.DeployRecord(History, null)!.Commit);
        // A file caught mid-write, or not the history's shape.
        Assert.Null(DeskHostText.DeployRecord("[{\"toCommit\": \"0123", null));
        Assert.Null(DeskHostText.DeployRecord("\"text\"", null));
    }

    [Fact]
    public void Uptime_reads_in_days_and_hours_or_hours_and_minutes()
    {
        Assert.Equal("3 days 4 hours", GatewayServer.Span(new TimeSpan(3, 4, 59, 0)));
        Assert.Equal("1 day 0 hours", GatewayServer.Span(TimeSpan.FromDays(1)));
        Assert.Equal("5 hours 1 minute", GatewayServer.Span(new TimeSpan(5, 1, 30)));
        Assert.Equal("12 minutes", GatewayServer.Span(TimeSpan.FromMinutes(12.5)));
    }

    [Fact]
    public void The_largest_tables_are_measured_as_hypertables_only_on_timescaledb()
    {
        string timescale = TableSizes.LargestSql(timescale: true, limit: 10);
        Assert.Contains("hypertable_size(", timescale);
        Assert.Contains("limit 10", timescale);
        Assert.Contains("\"IsHypertable\"", timescale);

        string plain = TableSizes.LargestSql(timescale: false, limit: 8);
        Assert.DoesNotContain("timescaledb_information", plain);
        Assert.Contains("limit 8", plain);
    }
}
