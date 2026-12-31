using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services.Notebooks;
using AlgoTrading.Contracts.Notebook;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Controllers;

/// <summary>Research notebooks: write, save and run them (docs/modules/research_notebook.md).</summary>
/// <remarks>
/// Admins only, reading included: a notebook runs Python on the desk's machine. The code runs in a locked box that can
/// read past candles and nothing else; no endpoint here, and nothing a cell can call, reaches a run, an order or a broker.
/// </remarks>
[Authorize(Policy = AuthorizationPolicies.AdminOnly)]
[RequireModule(PlatformModules.Notebook)]
[ApiController]
[Route("api/Notebooks")]
public sealed class NotebooksController(TradingDbContext db, NotebookRunner runner) : ControllerBase
{
    /// <summary>Every notebook, the one saved last first.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<NotebookSummary>>> List(CancellationToken cancellationToken)
        => Ok(await db.ResearchNotebooks.AsNoTracking()
            .OrderByDescending(x => x.UpdatedUtc).ThenBy(x => x.Id)
            // Projected: the cells and the outputs can be megabytes and the list shows neither.
            .Select(x => new NotebookSummary
            {
                Id = x.Id, Title = x.Title, Version = x.Version, CreatedUtc = x.CreatedUtc, UpdatedUtc = x.UpdatedUtc,
                UpdatedBy = x.UpdatedBy, RanUtc = x.RanUtc, RanMs = x.RanMs, RanOk = x.RanOk,
            })
            .ToListAsync(cancellationToken));

    [HttpPost]
    public async Task<ActionResult<NotebookDetail>> Create([FromBody] SaveNotebookRequest request, CancellationToken cancellationToken)
    {
        string title = NotebookCells.Title(request.Title);
        if (NotebookCells.Problem(title, request.Cells) is { } problem) return BadRequest(new { message = problem });

        var notebook = new ResearchNotebook
        {
            Title = title,
            CellsJson = NotebookCells.Write(request.Cells!),
            OwnerUserId = User.GetRequiredUserId(),
            UpdatedBy = User.GetUserName(),
        };
        db.ResearchNotebooks.Add(notebook);
        await db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = notebook.Id }, Detail(notebook));
    }

    [HttpGet("{id:long}")]
    public async Task<ActionResult<NotebookDetail>> Get(long id, CancellationToken cancellationToken)
        => await db.ResearchNotebooks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken) is { } notebook
            ? Ok(Detail(notebook))
            : Unknown(id);

    /// <summary>Saves the title and the cells, unless somebody saved since the caller loaded them (409).</summary>
    [HttpPut("{id:long}")]
    public async Task<ActionResult<NotebookSummary>> Save(long id, [FromBody] SaveNotebookRequest request, CancellationToken cancellationToken)
    {
        string title = NotebookCells.Title(request.Title);
        if (NotebookCells.Problem(title, request.Cells) is { } problem) return BadRequest(new { message = problem });

        var notebook = await db.ResearchNotebooks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (notebook is null) return Unknown(id);
        if (notebook.Version != request.Version) return SavedElsewhere(notebook.UpdatedBy, notebook.Version, request.Version);

        notebook.Title = title;
        notebook.CellsJson = NotebookCells.Write(request.Cells!);
        notebook.Version++;
        notebook.UpdatedUtc = DateTime.UtcNow;
        notebook.UpdatedBy = User.GetUserName();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return SavedElsewhere(null, request.Version + 1, request.Version);
        }

        return Ok(Fill(new NotebookSummary(), notebook));
    }

    /// <summary>Deletes a notebook and its results; there is no bin.</summary>
    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id, CancellationToken cancellationToken)
    {
        var notebook = await db.ResearchNotebooks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (notebook is null) return Unknown(id);

        runner.Of(id)?.Stopping.Cancel();
        db.ResearchNotebooks.Remove(notebook);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return SavedElsewhere(null, notebook.Version + 1, notebook.Version);
        }

        return NoContent();
    }

    /// <summary>
    /// Runs the saved notebook from its top to one cell, or all of it, in a fresh Python: a result never depends on
    /// the order things were clicked in. One run at a time on the desk; a second is refused.
    /// </summary>
    [HttpPost("{id:long}/run")]
    public async Task<ActionResult<NotebookRunProgress>> Run(long id, [FromBody] RunNotebookRequest request, CancellationToken cancellationToken)
    {
        var notebook = await db.ResearchNotebooks.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (notebook is null) return Unknown(id);
        if (notebook.Version != request.Version) return SavedElsewhere(notebook.UpdatedBy, notebook.Version, request.Version);

        var cells = NotebookCells.CodeThrough(NotebookCells.ReadCells(notebook.CellsJson), request.Through);
        if (cells is null) return BadRequest(new { message = "That cell is not one that runs." });
        if (cells.Count == 0) return BadRequest(new { message = "There is no code to run yet. Add a data or a Python cell." });

        var (run, started) = runner.Start(id, cells);
        return started
            ? Accepted(run.Progress(0))
            : Conflict(new { message = run.NotebookId == id ? "This notebook is already running." : "Another notebook is running. One runs at a time." });
    }

    /// <summary>What has happened in the notebook's run since <paramref name="from"/>. 404 when no run is known: the API was restarted.</summary>
    [HttpGet("{id:long}/run")]
    public ActionResult<NotebookRunProgress> Progress(long id, [FromQuery] int from = 0)
        => runner.Of(id) is { } run
            ? Ok(run.Progress(from))
            : NotFound(new { message = "The run is gone: the server was restarted. Run the cells again." });

    /// <summary>Stops the notebook's run. Cells that had ended keep their results.</summary>
    [HttpDelete("{id:long}/run")]
    public IActionResult Stop(long id)
    {
        runner.Of(id)?.Stopping.Cancel();
        return NoContent();
    }

    private NotFoundObjectResult Unknown(long id) => NotFound(new { message = $"Notebook {id} does not exist." });

    private ConflictObjectResult SavedElsewhere(string? by, int latest, int loaded) => Conflict(new
    {
        message = $"{(string.IsNullOrWhiteSpace(by) ? "Somebody" : by)} saved this notebook in another window (version {latest}); this page has version {loaded}.",
        version = latest,
    });

    private NotebookDetail Detail(ResearchNotebook notebook) => Fill(new NotebookDetail
    {
        Cells = NotebookCells.ReadCells(notebook.CellsJson),
        Outputs = NotebookCells.ReadOutputs(notebook.OutputsJson),
        RunId = runner.Of(notebook.Id) is { Running: true } run ? run.Id : null,
    }, notebook);

    private static T Fill<T>(T dto, ResearchNotebook notebook) where T : NotebookSummary
    {
        (dto.Id, dto.Title, dto.Version) = (notebook.Id, notebook.Title, notebook.Version);
        (dto.CreatedUtc, dto.UpdatedUtc, dto.UpdatedBy) = (notebook.CreatedUtc, notebook.UpdatedUtc, notebook.UpdatedBy);
        (dto.RanUtc, dto.RanMs, dto.RanOk) = (notebook.RanUtc, notebook.RanMs, notebook.RanOk);
        return dto;
    }
}
