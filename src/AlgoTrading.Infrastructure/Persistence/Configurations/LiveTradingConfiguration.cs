using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="LiveRoute"/>.</summary>
public class LiveRouteConfiguration : IEntityTypeConfiguration<LiveRoute>
{
    public void Configure(EntityTypeBuilder<LiveRoute> builder)
    {
        builder.ToTable("live_routes");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.StrategyName).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Mode).IsRequired().HasMaxLength(16);
        builder.Property(x => x.HaltReason).HasMaxLength(500);
        builder.Property(x => x.UpdatedBy).IsRequired().HasMaxLength(100);

        // One choice per script.
        builder.HasIndex(x => new { x.UserId, x.StrategyName }).IsUnique();
    }
}

/// <summary>EF configuration for <see cref="LiveTradeEvent"/>.</summary>
public class LiveTradeEventConfiguration : IEntityTypeConfiguration<LiveTradeEvent>
{
    public void Configure(EntityTypeBuilder<LiveTradeEvent> builder)
    {
        builder.ToTable("live_trade_events");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Mode).IsRequired().HasMaxLength(8);
        builder.Property(x => x.Kind).IsRequired().HasMaxLength(24);
        builder.Property(x => x.Severity).IsRequired().HasMaxLength(8);
        builder.Property(x => x.StrategyName).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Symbol).HasMaxLength(64);
        builder.Property(x => x.Side).HasMaxLength(4);
        builder.Property(x => x.Price).HasPrecision(18, 4);
        builder.Property(x => x.Bid).HasPrecision(18, 4);
        builder.Property(x => x.Ask).HasPrecision(18, 4);
        builder.Property(x => x.Ltp).HasPrecision(18, 4);
        builder.Property(x => x.IndexPrice).HasPrecision(18, 4);
        builder.Property(x => x.Pnl).HasPrecision(18, 2);
        builder.Property(x => x.OrderId).HasMaxLength(64);
        builder.Property(x => x.Tag).HasMaxLength(40);
        builder.Property(x => x.Message).IsRequired().HasMaxLength(1000);

        // The page and the download read one day in order.
        builder.HasIndex(x => new { x.TradingDay, x.Id });
    }
}

/// <summary>EF configuration for <see cref="LivePosition"/>.</summary>
public class LivePositionConfiguration : IEntityTypeConfiguration<LivePosition>
{
    public void Configure(EntityTypeBuilder<LivePosition> builder)
    {
        builder.ToTable("live_positions");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Mode).IsRequired().HasMaxLength(8);
        builder.Property(x => x.StrategyName).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Symbol).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16);
        builder.Property(x => x.ExitReason).HasMaxLength(200);
        builder.Property(x => x.SlTag).HasMaxLength(40);
        builder.Property(x => x.SlOrderId).HasMaxLength(200);
        builder.Property(x => x.SlTrigger).HasPrecision(18, 4);
        builder.Property(x => x.SlLimit).HasPrecision(18, 4);
        builder.Property(x => x.EntryPrice).HasPrecision(18, 4);
        builder.Property(x => x.ExitPrice).HasPrecision(18, 4);
        builder.Property(x => x.PaperEntryPrice).HasPrecision(18, 4);
        builder.Property(x => x.PaperExitPrice).HasPrecision(18, 4);
        builder.Property(x => x.GrossPnl).HasPrecision(18, 2);
        builder.Property(x => x.Charges).HasPrecision(18, 2);
        builder.Property(x => x.NetPnl).HasPrecision(18, 2);

        // The router finds a run's open position in a contract; the page reads a day.
        builder.HasIndex(x => new { x.RunId, x.Symbol, x.Mode, x.Status });
        builder.HasIndex(x => new { x.TradingDay, x.Mode });
    }
}
