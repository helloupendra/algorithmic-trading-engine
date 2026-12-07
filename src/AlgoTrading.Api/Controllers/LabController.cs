// src/AlgoTrading.Api/Controllers/LabController.cs
using System.Text.Json;
using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Contracts.Lab;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// The Strategy Lab (docs/modules/strategy_lab.md, section 4): saved strategies, the owner's words read into a
/// spec, the spec checked, what data exists, and backtests run by <c>tools/lab_runner.py</c>.
/// </summary>
/// <remarks>
/// Admin only, as starting a backtest is: every endpoint here starts a Python process on the desk's box or
/// changes what one does. The exceptions are the runner's own: it signs in with the engine's Service account,
/// reads its run (GET runs/{id}) and reports progress, its result or its failure. An admin may make those calls
/// too, as for every runner callback on the platform. A view-only account reads what is stored (the strategies,
/// the runs and their reports, the coverage) and nothing that starts a process: a trade's chart stays the admin's.
/// </remarks>
[RequireModule(PlatformModules.Backtesting)]
[ApiController]
[Route("api/[controller]")]
public class LabController : ControllerBase
{
    /// <summary>The runner's account, and an admin.</summary>
    public const string RunnerOrAdmin = UserRoles.Service + "," + UserRoles.Admin;

    /// <summary>
    /// The stored strategies and their reports, read: an admin, and a view-only account, which is shown the desk's
    /// research and starts none of it.
    /// </summary>
    public const string Readers = UserRoles.Admin + "," + UserRoles.Viewer;

    /// <summary>A report holds every trade: a five-year run on one-minute candles runs to tens of megabytes.</summary>
    private const long MaxResultBytes = 64L * 1024 * 1024;

    private readonly LabStrategies _strategies;
    private readonly LabRunViews _views;
    private readonly LabRunControl _control;
    private readonly LabTool _tool;
    private readonly LabCoverage _coverage;
    private readonly TradingDbContext _db;
    private readonly ILogger<LabController> _logger;

    public LabController(
        LabStrategies strategies,
        LabRunViews views,
        LabRunControl control,
        LabTool tool,
        LabCoverage coverage,
        TradingDbContext db,
        ILogger<LabController> logger)
    {
        _strategies = strategies;
        _views = views;
        _control = control;
        _tool = tool;
        _coverage = coverage;
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------
    // Saved strategies
    // ------------------------------------------------------------------

    /// <summary>Every saved strategy, the most recently changed first, with its newest run.</summary>
    [Authorize(Roles = Readers)]
    [HttpGet("strategies")]
    public async Task<ActionResult<List<LabStrategyListItem>>> ListStrategies(CancellationToken cancellationToken)
        => Ok(await _strategies.ListAsync(cancellationToken));

    /// <summary>Saves a strategy: its name, its words, its spec (either may wait).</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("strategies")]
    public async Task<IActionResult> CreateStrategy([FromBody] SaveLabStrategyRequest? request, CancellationToken cancellationToken)
    {
        if (LabRequests.ValidateStrategy(request, out var input) is { } error)
            return BadRequest(new { message = error });

        var id = await _strategies.CreateAsync(input!, User.GetRequiredUserId(), cancellationToken);
        return Ok(new { id });
    }

    [Authorize(Roles = Readers)]
    [HttpGet("strategies/{id:long}")]
    public async Task<ActionResult<LabStrategyResponse>> GetStrategy(long id, CancellationToken cancellationToken)
    {
        var strategy = await _strategies.GetAsync(id, cancellationToken);
        return strategy is null ? NotFound(new { message = $"Lab strategy {id} not found." }) : Ok(strategy);
    }

    /// <summary>Replaces a strategy's name, words and spec.</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPut("strategies/{id:long}")]
    public async Task<ActionResult<LabStrategyResponse>> UpdateStrategy(long id, [FromBody] SaveLabStrategyRequest? request, CancellationToken cancellationToken)
    {
        if (LabRequests.ValidateStrategy(request, out var input) is { } error)
            return BadRequest(new { message = error });

        var strategy = await _strategies.UpdateAsync(id, input!, cancellationToken);
        return strategy is null ? NotFound(new { message = $"Lab strategy {id} not found." }) : Ok(strategy);
    }

    /// <summary>Deletes a strategy. Its runs stay, each with its own copy of the spec.</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpDelete("strategies/{id:long}")]
    public async Task<IActionResult> DeleteStrategy(long id, CancellationToken cancellationToken)
        => await _strategies.DeleteAsync(id, cancellationToken)
            ? NoContent()
            : NotFound(new { message = $"Lab strategy {id} not found." });

    // ------------------------------------------------------------------
    // Words, checks and data
    // ------------------------------------------------------------------

    /// <summary>The owner's words read into a spec by the desk's language model (lab_tool.py parse, up to 2 minutes).</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("parse")]
    public async Task<IActionResult> Parse([FromBody] LabParseRequest? request, CancellationToken cancellationToken)
    {
        if (LabRequests.ValidateParse(request, out var text) is { } error)
            return BadRequest(new { message = error });

        var result = await _tool.ParseAsync(text, cancellationToken);
        return result.Ok ? Ok(result.Output) : ToolFailed(result);
    }

    /// <summary>A spec validated, defaults filled and read back in words (lab_tool.py check, up to 15 seconds).</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("check")]
    public async Task<IActionResult> Check([FromBody] LabCheckRequest? request, CancellationToken cancellationToken)
    {
        if (LabRequests.ValidateCheck(request, out var spec) is { } error)
            return BadRequest(new { message = error });

        var result = await _tool.CheckAsync(spec, cancellationToken);
        return result.Ok ? Ok(result.Output) : ToolFailed(result);
    }

    /// <summary>The days the Lab can run an index on; kept for ten minutes.</summary>
    [Authorize(Roles = Readers)]
    [HttpGet("coverage")]
    public async Task<ActionResult<LabCoverageResponse>> GetCoverage([FromQuery] string? underlying, CancellationToken cancellationToken)
    {
        var key = LabCoverage.Normalize(underlying);
        if (key is null)
            return BadRequest(new { message = $"underlying must be one of {string.Join(", ", LabCoverage.Indices.Keys)}." });

        return Ok(await _coverage.GetAsync(key, cancellationToken));
    }

    // ------------------------------------------------------------------
    // Runs
    // ------------------------------------------------------------------

    /// <summary>
    /// Checks the spec, stores the run with the checked spec and starts it, or queues it behind the run that is
    /// going: one Lab run runs at a time.
    /// </summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("runs")]
    public async Task<IActionResult> StartRun([FromBody] StartLabRunRequest? request, CancellationToken cancellationToken)
    {
        if (LabRequests.ValidateRun(request, out var input) is { } error)
            return BadRequest(new { message = error });

        if (request!.StrategyId is { } strategyId && !await _strategies.ExistsAsync(strategyId, cancellationToken))
            return NotFound(new { message = $"Lab strategy {strategyId} not found." });

        var check = await _tool.CheckAsync(input!.Spec, cancellationToken);
        if (!check.Ok) return ToolFailed(check);

        var answer = check.Output!.Value;
        if (!answer.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "The Lab's check gave no verdict." });

        if (ok.ValueKind == JsonValueKind.False)
        {
            return BadRequest(new
            {
                message = "The spec has errors; fix them and start the run again.",
                errors = answer.TryGetProperty("errors", out var errors) ? errors : default(JsonElement?),
            });
        }

        if (!answer.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object)
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "The Lab's check passed the spec but did not return it." });

        var underlying = LabCoverage.Normalize(StringOf(spec, "underlying"));
        if (underlying is null)
            return BadRequest(new { message = $"spec.underlying must be one of {string.Join(", ", LabCoverage.Indices.Keys)}." });

        var coverage = await _coverage.GetAsync(underlying, cancellationToken);
        if (LabRequests.ValidatePeriod(input.From, input.To, coverage) is { } periodError)
            return BadRequest(new { message = periodError });

        var name = input.Name ?? StringOf(spec, "name")?.Trim();
        if (string.IsNullOrEmpty(name)) name = $"{underlying} lab run";
        if (name.Length > LabRequests.MaxNameLength) name = name[..LabRequests.MaxNameLength];

        var run = new LabRun
        {
            StrategyId = request.StrategyId,
            Name = name,
            SpecJson = spec.GetRawText(),
            FromDate = input.From,
            ToDate = input.To,
            Status = LabRunStatus.Pending,
            Progress = 0,
            Message = "Waiting its turn",
            UserId = User.GetRequiredUserId(),
            CreatedUtc = DateTime.UtcNow,
        };
        _db.LabRuns.Add(run);
        await _db.SaveChangesAsync(CancellationToken.None);

        _logger.LogInformation("Lab run {RunId} ({Name}, {Underlying} {From:yyyy-MM-dd} → {To:yyyy-MM-dd}) queued by {User}.",
            run.Id, run.Name, underlying, run.FromDate, run.ToDate, User.GetUserName());

        // Not the request's token: once the row exists, a client hanging up must not leave it half-started.
        await _control.StartNextAsync();
        return Ok(new { id = run.Id });
    }

    /// <summary>The newest 200 runs, without their reports.</summary>
    [Authorize(Roles = Readers)]
    [HttpGet("runs")]
    public async Task<ActionResult<List<LabRunListItem>>> ListRuns(CancellationToken cancellationToken)
        => Ok(await _views.ListAsync(cancellationToken));

    /// <summary>One run with its spec and, once completed, its report. The runner reads its instructions here.</summary>
    [Authorize(Roles = RunnerOrAdmin + "," + UserRoles.Viewer)]
    [HttpGet("runs/{id:long}")]
    public async Task<ActionResult<LabRunResponse>> GetRun(long id, CancellationToken cancellationToken)
    {
        var run = await _views.GetAsync(id, cancellationToken);
        return run is null ? NotFound(new { message = $"Lab run {id} not found." }) : Ok(run);
    }

    /// <summary>Stops the run if it is going or queued, then deletes it.</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpDelete("runs/{id:long}")]
    public async Task<IActionResult> DeleteRun(long id)
    {
        var stop = await _control.StopAsync(id, User.GetUserName() ?? "unknown");
        if (stop.Outcome == LabStopOutcome.NotFound)
            return NotFound(new { message = $"Lab run {id} not found." });

        try
        {
            if (!await _control.DeleteAsync(id))
                return NotFound(new { message = $"Lab run {id} not found." });
        }
        catch (InvalidOperationException ex)
        {
            // The stop could not close it (its row could not be written): it stays, stoppable again.
            return Conflict(new { message = ex.Message });
        }

        _logger.LogInformation("Lab run {RunId} deleted by {User}.", id, User.GetUserName());
        return NoContent();
    }

    /// <summary>Stops a run: its runner is sent SIGTERM, then killed; a queued run never starts.</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpPost("runs/{id:long}/stop")]
    public async Task<IActionResult> StopRun(long id)
    {
        var stop = await _control.StopAsync(id, User.GetUserName() ?? "unknown");
        return stop.Outcome switch
        {
            LabStopOutcome.NotFound => NotFound(new { message = $"Lab run {id} not found." }),
            LabStopOutcome.NotOpen => BadRequest(new { message = $"Lab run {id} is not running: it is {stop.Status}." }),
            _ => Ok(new
            {
                status = stop.Status,
                message = stop.Status == LabRunStatus.Stopped
                    ? $"Stopped lab run {id}."
                    : $"Lab run {id} had already ended: {stop.Status}.",
            }),
        };
    }

    /// <summary>The day's 1-minute index bars and the traded option's bars behind one trade (lab_tool.py chart).</summary>
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    [HttpGet("runs/{id:long}/chart")]
    public async Task<IActionResult> GetChart(long id, [FromQuery] int? trade, CancellationToken cancellationToken)
    {
        if (trade is not > 0)
            return BadRequest(new { message = "trade is required: the trade's number (n) in the report." });

        var run = await _db.LabRuns.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new { x.Status, x.SpecJson, x.ResultJson })
            .FirstOrDefaultAsync(cancellationToken);
        if (run is null)
            return NotFound(new { message = $"Lab run {id} not found." });
        if (run.Status != LabRunStatus.Completed || run.ResultJson is null)
            return BadRequest(new { message = $"Lab run {id} has no report: it is {run.Status}." });

        var found = FindTrade(run.ResultJson, trade.Value);
        if (found is null)
            return NotFound(new { message = $"Trade {trade} is not in lab run {id}." });

        var spec = LabRunViews.ParseJson(run.SpecJson);
        if (spec is null)
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = $"Lab run {id} has an unreadable spec." });

        var result = await _tool.ChartAsync(spec.Value, found.Value, cancellationToken);
        return result.Ok ? Ok(result.Output) : ToolFailed(result);
    }

    // ------------------------------------------------------------------
    // The runner's reports
    // ------------------------------------------------------------------

    /// <summary>The runner's progress: <c>{progress: 0–100, message}</c>.</summary>
    [Authorize(Roles = RunnerOrAdmin)]
    [HttpPost("runs/{id:long}/progress")]
    public async Task<IActionResult> ReportProgress(long id, [FromBody] LabProgressRequest? request)
    {
        if (LabRequests.ValidateProgress(request, out var progress, out var message) is { } error)
            return BadRequest(new { message = error });

        return Reported(id, await _control.ReportProgressAsync(id, progress, message));
    }

    /// <summary>The runner's result: <c>{result: the report}</c>. The run is Completed.</summary>
    [Authorize(Roles = RunnerOrAdmin)]
    [RequestSizeLimit(MaxResultBytes)]
    [HttpPost("runs/{id:long}/complete")]
    public async Task<IActionResult> CompleteRun(long id, [FromBody] LabCompleteRequest? request)
    {
        if (LabRequests.ValidateComplete(request, out var resultJson) is { } error)
            return BadRequest(new { message = error });

        return Reported(id, await _control.CompleteAsync(id, resultJson));
    }

    /// <summary>The runner's failure: <c>{error}</c>. The run is Failed with that reason.</summary>
    [Authorize(Roles = RunnerOrAdmin)]
    [HttpPost("runs/{id:long}/fail")]
    public async Task<IActionResult> FailRun(long id, [FromBody] LabFailRequest? request)
        => Reported(id, await _control.FailAsync(id, LabRequests.ValidateFail(request)));

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// 409 for a report on a run that is not Running: it was stopped, or already gave its verdict. The runner
    /// should then stop working on it.
    /// </summary>
    private IActionResult Reported(long id, LabReportResult result) => result.Outcome switch
    {
        LabReportOutcome.NotFound => NotFound(new { message = $"Lab run {id} not found." }),
        LabReportOutcome.NotRunning => Conflict(new { message = $"Lab run {id} is not running: it is {result.Status}.", status = result.Status }),
        _ => Ok(new { status = result.Status }),
    };

    /// <summary>A tool that gave no answer: 504 when it ran out of time, 502 when it failed or said nonsense.</summary>
    private ObjectResult ToolFailed(LabToolResult result) => result.Failure switch
    {
        LabToolFailure.TimedOut => StatusCode(StatusCodes.Status504GatewayTimeout, new { message = result.Error }),
        LabToolFailure.Missing => StatusCode(StatusCodes.Status500InternalServerError, new { message = result.Error }),
        _ => StatusCode(StatusCodes.Status502BadGateway, new { message = result.Error }),
    };

    private static string? StringOf(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The trade numbered <paramref name="n"/> in a report's <c>trades</c>; null when there is none.</summary>
    internal static JsonElement? FindTrade(string resultJson, int n)
    {
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("trades", out var trades)
                || trades.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var trade in trades.EnumerateArray())
            {
                if (trade.ValueKind == JsonValueKind.Object
                    && trade.TryGetProperty("n", out var number)
                    && number.ValueKind == JsonValueKind.Number
                    && number.TryGetInt32(out var value)
                    && value == n)
                    return trade.Clone();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
