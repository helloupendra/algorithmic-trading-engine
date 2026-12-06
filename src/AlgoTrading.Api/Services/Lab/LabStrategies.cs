// src/AlgoTrading.Api/Services/Lab/LabStrategies.cs
using AlgoTrading.Contracts.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>The Lab's saved strategies: list, read, save, change and delete.</summary>
/// <remarks>
/// Input arrives checked (<see cref="LabRequests.ValidateStrategy"/>). Deleting a strategy keeps its runs: each
/// carries its own spec, and the database sets their StrategyId to null.
/// </remarks>
public sealed class LabStrategies
{
    private readonly TradingDbContext _db;
    private readonly LabRunViews _runs;

    public LabStrategies(TradingDbContext db, LabRunViews runs)
    {
        _db = db;
        _runs = runs;
    }

    /// <summary>Every saved strategy, the most recently changed first, each with its newest run.</summary>
    public async Task<List<LabStrategyListItem>> ListAsync(CancellationToken cancellationToken)
    {
        var rows = await _db.LabStrategies.AsNoTracking()
            .OrderByDescending(x => x.UpdatedUtc)
            .ThenByDescending(x => x.Id)
            .Select(x => new { x.Id, x.Name, x.UpdatedUtc })
            .ToListAsync(cancellationToken);

        var lastRuns = await _runs.LastRunsAsync(rows.Select(r => r.Id).ToList(), cancellationToken);

        return rows.Select(r => new LabStrategyListItem
        {
            Id = r.Id,
            Name = r.Name,
            UpdatedUtc = r.UpdatedUtc,
            LastRun = lastRuns.GetValueOrDefault(r.Id),
        }).ToList();
    }

    /// <summary>One strategy with its words and spec; null when there is none.</summary>
    public async Task<LabStrategyResponse?> GetAsync(long id, CancellationToken cancellationToken)
    {
        var strategy = await _db.LabStrategies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        return strategy is null ? null : ToResponse(strategy);
    }

    public Task<bool> ExistsAsync(long id, CancellationToken cancellationToken)
        => _db.LabStrategies.AsNoTracking().AnyAsync(x => x.Id == id, cancellationToken);

    /// <summary>Saves a new strategy for <paramref name="userId"/>; returns its id.</summary>
    public async Task<long> CreateAsync(LabRequests.StrategyInput input, long userId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var strategy = new LabStrategy
        {
            Name = input.Name,
            Text = input.Text,
            SpecJson = input.SpecJson,
            UserId = userId,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        _db.LabStrategies.Add(strategy);
        await _db.SaveChangesAsync(cancellationToken);
        return strategy.Id;
    }

    /// <summary>Replaces a strategy's name, words and spec; null when there is none.</summary>
    public async Task<LabStrategyResponse?> UpdateAsync(long id, LabRequests.StrategyInput input, CancellationToken cancellationToken)
    {
        var strategy = await _db.LabStrategies.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (strategy is null) return null;

        strategy.Name = input.Name;
        strategy.Text = input.Text;
        strategy.SpecJson = input.SpecJson;
        strategy.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return ToResponse(strategy);
    }

    /// <summary>Deletes a strategy; its runs stay. False when there is none.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken cancellationToken)
    {
        var strategy = await _db.LabStrategies.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (strategy is null) return false;

        _db.LabStrategies.Remove(strategy);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static LabStrategyResponse ToResponse(LabStrategy strategy) => new()
    {
        Id = strategy.Id,
        Name = strategy.Name,
        Text = strategy.Text,
        Spec = LabRunViews.ParseJson(strategy.SpecJson),
        CreatedUtc = strategy.CreatedUtc,
        UpdatedUtc = strategy.UpdatedUtc,
    };
}
