using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class OptionContractBarConfiguration : IEntityTypeConfiguration<OptionContractBar>
{
    public void Configure(EntityTypeBuilder<OptionContractBar> builder)
    {
        builder.ToTable("option_contract_bars");

        // One row per contract, resolution and bar: a pull run twice inserts nothing
        // twice (ON CONFLICT DO NOTHING). No surrogate id, which would be one more
        // index on some three and a half million rows a day. The key holds the
        // partitioning column, as a hypertable's unique indexes must.
        builder.HasKey(x => new { x.Symbol, x.Resolution, x.BarStartUtc });

        builder.Property(x => x.Symbol).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Underlying).HasMaxLength(32).IsRequired();
        builder.Property(x => x.OptionType).HasMaxLength(2).IsRequired();
        builder.Property(x => x.Resolution).HasMaxLength(8).IsRequired();
        builder.Property(x => x.SourceKey).HasMaxLength(32).IsRequired();

        builder.Property(x => x.Strike).HasPrecision(18, 2);
        builder.Property(x => x.Open).HasPrecision(18, 4);
        builder.Property(x => x.High).HasPrecision(18, 4);
        builder.Property(x => x.Low).HasPrecision(18, 4);
        builder.Property(x => x.Close).HasPrecision(18, 4);

        // A stock's contracts over a time range: the other read research makes.
        builder.HasIndex(x => new { x.Underlying, x.BarStartUtc })
            .HasDatabaseName("ix_option_contract_bars_underlying_time");
    }
}
