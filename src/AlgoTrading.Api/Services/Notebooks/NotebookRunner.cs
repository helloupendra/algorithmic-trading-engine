// src/AlgoTrading.Api/Services/Notebooks/NotebookRunner.cs
using System.Text.Json;
using AlgoTrading.Contracts.Notebook;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.Notebooks;

/// <summary>One run of a notebook: what was asked, and everything that has happened in it.</summary>
public sealed class NotebookRun(long notebookId, IReadOnlyList<NotebookCell> cells)
{
    private readonly Lock _lock = new();
    private readonly List<JsonElement> _events = [];

    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public long NotebookId { get; } = notebookId;
    public IReadOnlyList<NotebookCell> Cells { get; } = cells;
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public CancellationTokenSource Stopping { get; } = new();

    public bool Running { get; private set; } = true;
    public bool Ok { get; private set; }
    public int Ms { get; private set; }
    public string? Error { get; private set; }

    public void Add(JsonElement happened)
    {
        lock (_lock) _events.Add(happened);
    }

    /// <summary>The box is gone and nothing more will happen; the run still counts as on until its result is saved.</summary>
    public void Result(bool ok, int ms, string? error)
    {
        lock (_lock) (Ok, Ms, Error) = (ok, ms, error);
    }

    public void Finish()
    {
        lock (_lock) Running = false;
    }

    public NotebookRunProgress Progress(int from)
    {
        lock (_lock)
        {
            from = Math.Clamp(from, 0, _events.Count);
            return new NotebookRunProgress(Id, Running, _events.Count, _events.Skip(from).ToList(), Ok, Error);
        }
    }

    /// <summary>What each cell that ran to its end made.</summary>
    public IReadOnlyDictionary<string, NotebookCellOutput> Outputs()
    {
        lock (_lock)
        {
            var outs = _events.Where(e => Kind(e) == "out").ToLookup(CellOf, e => e.GetProperty("out"));
            return _events.Where(e => Kind(e) == "end").ToDictionary(CellOf, e => new NotebookCellOutput(
                Id, IndexOf(CellOf(e)), e.GetProperty("ok").GetBoolean(), e.GetProperty("ms").GetInt32(), outs[CellOf(e)].ToList()));
        }
    }

    internal static string? Kind(JsonElement happened) => happened.GetProperty("t").GetString();

    private static string CellOf(JsonElement happened) => happened.GetProperty("cell").GetString()!;

    private int IndexOf(string cell)
    {
        for (int i = 0; i < Cells.Count; i++)
            if (Cells[i].Id == cell) return i;
        return -1;
    }
}

/// <summary>
/// Runs notebooks, one at a time: each is a box with up to one CPU and 1 GB, on the machine that runs the live desk.
/// </summary>
/// <remarks>
/// A run belongs to no request: the page may be closed and opened again while it is on. It lives in memory, so an API
/// restart ends it; its box ends with it (<see cref="NotebookHostProcess"/>) and the notebook keeps its last results.
/// </remarks>
public sealed class NotebookRunner(INotebookHost host, IServiceScopeFactory scopes, ILogger<NotebookRunner> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Unexpected = "The run could not go on. The API's log has the reason.";

    private readonly Lock _lock = new();
    private NotebookRun? _run;

    /// <summary>Starts these cells, or gives back the run that is in the way.</summary>
    public (NotebookRun Run, bool Started) Start(long notebookId, IReadOnlyList<NotebookCell> cells)
    {
        NotebookRun run;
        lock (_lock)
        {
            if (_run is { Running: true } busy) return (busy, false);
            _run = run = new NotebookRun(notebookId, cells);
        }

        _ = Task.Run(() => GoAsync(run));
        return (run, true);
    }

    /// <summary>The notebook's run that is on, or the one that just ended; null when neither is known here.</summary>
    public NotebookRun? Of(long notebookId)
    {
        lock (_lock) return _run?.NotebookId == notebookId ? _run : null;
    }

    private async Task GoAsync(NotebookRun run)
    {
        bool ok = false;
        int ms = 0;
        string? error = Unexpected;
        try
        {
            var request = JsonSerializer.Serialize(new { cells = run.Cells.Select(c => new { c.Id, c.Source }) }, Json);
            await foreach (var line in host.RunAsync(request, run.Stopping.Token))
            {
                using var parsed = JsonDocument.Parse(line);
                var happened = parsed.RootElement.Clone();
                if (NotebookRun.Kind(happened) != "done")
                {
                    run.Add(happened);
                    continue;
                }

                ok = happened.GetProperty("ok").GetBoolean();
                ms = happened.GetProperty("ms").GetInt32();
                error = happened.GetProperty("error").GetString();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A run of notebook {Notebook} broke.", run.NotebookId);
        }

        run.Result(ok, ms, error);
        try
        {
            if (error is null) await SaveAsync(run);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The results of notebook {Notebook} could not be saved.", run.NotebookId);
            run.Result(ok, ms, "The cells ran, and their results could not be saved. Run them again.");
        }
        finally
        {
            run.Finish();
        }
    }

    private async Task SaveAsync(NotebookRun run)
    {
        // The cells may be saved again while this is written: read, merge and try again, as often as that happens.
        for (int attempt = 1; ; attempt++)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var notebook = await db.ResearchNotebooks.FirstOrDefaultAsync(x => x.Id == run.NotebookId);
            if (notebook is null) return;               // deleted while it ran

            notebook.OutputsJson = NotebookCells.Write(NotebookCells.After(
                NotebookCells.ReadOutputs(notebook.OutputsJson), NotebookCells.ReadCells(notebook.CellsJson), run));
            (notebook.RanUtc, notebook.RanMs, notebook.RanOk) = (DateTime.UtcNow, run.Ms, run.Ok);
            try
            {
                await db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 10)
            {
            }
        }
    }
}
