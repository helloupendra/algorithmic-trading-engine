using AlgoTrading.Api.Controllers;
using AlgoTrading.Api.Services.DataGateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlgoTrading.UnitTests;

/// <summary>GET /api/Deploy/live: the commit that is live, never one a deploy was held back from.</summary>
public sealed class DeployLiveTests : IDisposable
{
    private const string Live = "49d48ed8aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly string _root = Directory.CreateTempSubdirectory("deploy-live-").FullName;

    public DeployLiveTests()
    {
        // 31 Dec 2026: the gate held aed32e4a back at 15:29 and wrote a line about it; the desk stayed on 49d48ed8.
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        File.WriteAllText(Path.Combine(_root, "data", "deploy-history.json"), """
            [
              { "startedUtc": "2026-12-31T09:59:00Z", "finishedUtc": "2026-12-31T09:59:02Z", "outcome": "skipped",
                "summary": "Deferred: the session is open", "fromCommit": "49d48ed8", "toCommit": "aed32e4a",
                "commits": ["aed32e4a Notebook page"], "filesChanged": 9, "steps": [], "machine": "desk-host-example" },
              { "startedUtc": "2026-12-31T00:10:00Z", "finishedUtc": "2026-12-31T00:14:00Z", "outcome": "ok",
                "summary": "API rebuilt and restarted", "fromCommit": "2c3cf897", "toCommit": "49d48ed8",
                "commits": ["49d48ed8 An earlier change"], "filesChanged": 3, "steps": [], "machine": "desk-host-example" }
            ]
            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void It_is_the_desk_s_own_mark_and_the_build_of_this_api_not_the_newest_line_of_the_history()
    {
        File.WriteAllText(Path.Combine(_root, DeskHost.DeployedShaFile), Live + "\n");

        var live = Read();

        Assert.Equal(Live[..8], live.DeployedCommit);
        Assert.Equal(DeskHost.ApiCommit, live.ApiCommit);
        Assert.Equal(BackendController.StartedUtc, live.ApiStartedUtc);
    }

    [Fact]
    public void Without_the_mark_a_held_back_deploy_is_still_not_the_live_one()
    {
        Assert.NotEqual("aed32e4a", Read().DeployedCommit);
    }

    private DeployLiveDto Read()
    {
        var controller = new DeployController(RecapClockTests.Inert<IWebHostEnvironment>.Create(), NullLogger<DeployController>.Instance);
        var desk = new DeskHost(_root, [_root], NullLogger<DeskHost>.Instance);
        return Assert.IsType<DeployLiveDto>(Assert.IsType<OkObjectResult>(controller.GetLive(desk)).Value);
    }
}
