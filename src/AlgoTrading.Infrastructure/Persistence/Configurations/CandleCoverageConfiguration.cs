using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="CandleCoverage"/>: one row per (symbol, resolution) of the candles table.</summary>
public class CandleCoverageConfiguration : IEntityTypeConfiguration<CandleCoverage>
{
    public void Configure(EntityTypeBuilder<CandleCoverage> builder)
    {
        builder.ToTable("candle_coverage");
        builder.HasKey(x => new { x.Symbol, x.Resolution });

        // The widths of the candles' own columns, so every pair fits.
        builder.Property(x => x.Symbol).IsRequired().HasMaxLength(50);
        builder.Property(x => x.Resolution).IsRequired().HasMaxLength(20);
        builder.Property(x => x.FirstUtc).IsRequired();
        builder.Property(x => x.LastUtc).IsRequired();
        builder.Property(x => x.BarCount).IsRequired();
        builder.Property(x => x.CountedUtc).IsRequired();
    }
}
