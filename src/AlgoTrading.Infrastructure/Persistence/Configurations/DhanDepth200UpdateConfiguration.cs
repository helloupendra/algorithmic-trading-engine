using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class DhanDepth200UpdateConfiguration : IEntityTypeConfiguration<DhanDepth200Update>
{
    public void Configure(EntityTypeBuilder<DhanDepth200Update> builder)
    {
        builder.ToTable("dhan_depth200_updates");

        // A TimescaleDB hypertable partitioned by ReceivedUtc, so the key holds it.
        // The key is also the only index, and in the order every read asks:
        // one instrument, a time range, both sides, each side's rows in order.
        // No identity column: Seq orders a side's rows, and an id would cost a
        // sequence and eight bytes a row for nothing a read uses.
        builder.HasKey(x => new { x.SecurityId, x.ReceivedUtc, x.Side, x.Seq });

        builder.Property(x => x.ExchangeSegment).HasMaxLength(16).IsRequired();
        builder.Property(x => x.Symbol).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Side).HasMaxLength(3).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(10).IsRequired();
        builder.Property(x => x.Note).HasMaxLength(120);

        builder.Property(x => x.PricesPaise).HasColumnType("integer[]").IsRequired();
        builder.Property(x => x.Quantities).HasColumnType("integer[]").IsRequired();
        builder.Property(x => x.Orders).HasColumnType("integer[]").IsRequired();
        builder.Property(x => x.Raw).HasColumnType("bytea");
    }
}
