// src/AlgoTrading.Api/Services/Notebooks/NotebookCells.cs
using System.Text.Json;
using System.Text.RegularExpressions;
using AlgoTrading.Contracts.Notebook;

namespace AlgoTrading.Api.Services.Notebooks;

/// <summary>What a notebook's cells may be, and how they and their outputs are kept.</summary>
public static partial class NotebookCells
{
    public const int MaxCells = 100;
    public const int MaxSource = 50_000;
    public const int MaxTotal = 500_000;
    public const int MaxTitle = 160;
    public const string DefaultTitle = "Untitled notebook";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex CellId();

    /// <summary>Why these cells cannot be saved, in words for the reader; null when they can.</summary>
    public static string? Problem(string title, IReadOnlyList<NotebookCell>? cells)
    {
        if (title.Length > MaxTitle) return $"The title can be {MaxTitle} characters at most.";
        if (cells is null) return "cells is required.";
        if (cells.Count > MaxCells) return $"A notebook can hold {MaxCells} cells.";

        var seen = new HashSet<string>();
        foreach (var cell in cells)
        {
            if (cell is null || cell.Id is null || !CellId().IsMatch(cell.Id) || !seen.Add(cell.Id))
                return "Every cell needs an id of its own.";
            if (cell.Kind is not ("note" or "data" or "python")) return $"A cell is a note, data or python, not '{cell.Kind}'.";
            if (cell.Source is null) return "Every cell needs a source, even an empty one.";
            if (cell.Source.Length > MaxSource) return $"One cell can hold {MaxSource:N0} characters.";
        }

        return cells.Sum(c => c.Source.Length) > MaxTotal ? $"A notebook can hold {MaxTotal:N0} characters in all." : null;
    }

    public static string Title(string? raw) => string.IsNullOrWhiteSpace(raw) ? DefaultTitle : raw.Trim();

    public static bool IsCode(NotebookCell cell) => cell.Kind != "note";

    /// <summary>The code cells from the top to one of them, or all of them; null when there is no such code cell.</summary>
    public static IReadOnlyList<NotebookCell>? CodeThrough(IReadOnlyList<NotebookCell> cells, string? through)
    {
        var code = cells.Where(IsCode).ToList();
        if (through is null) return code;
        int last = code.FindIndex(c => c.Id == through);
        return last < 0 ? null : code.Take(last + 1).ToList();
    }

    public static string Write(IReadOnlyList<NotebookCell> cells) => JsonSerializer.Serialize(cells, Json);

    public static IReadOnlyList<NotebookCell> ReadCells(string json) => JsonSerializer.Deserialize<List<NotebookCell>>(json, Json) ?? [];

    public static string Write(NotebookOutputs outputs) => JsonSerializer.Serialize(outputs, Json);

    public static NotebookOutputs ReadOutputs(string json) => JsonSerializer.Deserialize<NotebookOutputs>(json, Json) ?? new();

    /// <summary>
    /// The outputs after a run: what it made, beside what older runs made of cells it was not asked for. A cell it was
    /// asked for and never reached, because one above it failed, keeps nothing: its old result would read as this run's.
    /// </summary>
    public static NotebookOutputs After(NotebookOutputs old, IReadOnlyList<NotebookCell> cells, NotebookRun run)
    {
        var asked = run.Cells.Select(c => c.Id).ToHashSet();
        var here = cells.Select(c => c.Id).ToHashSet();
        var outputs = new NotebookOutputs();
        foreach (var (id, output) in old.Cells)
            if (here.Contains(id) && !asked.Contains(id)) outputs.Cells[id] = output;
        foreach (var (id, output) in run.Outputs())
            if (here.Contains(id)) outputs.Cells[id] = output;

        foreach (var id in outputs.Cells.Values.Select(c => c.Run).Distinct())
            if (id == run.Id) outputs.Runs[id] = new NotebookRanCode(run.StartedUtc, run.Cells.Select(c => c.Source).ToList());
            else if (old.Runs.TryGetValue(id, out var ran)) outputs.Runs[id] = ran;
        return outputs;
    }
}
