using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class DhanTradePacketConfiguration : IEntityTypeConfiguration<DhanTradePacket>
{
    public void Configure(EntityTypeBuilder<DhanTradePacket> builder)
    {
        builder.ToTable("dhan_trade_packets");

        // A TimescaleDB hypertable partitioned by ReceivedUtc, so the key holds it.
        // The key is also the only index, in the order a footprint reads: one
        // instrument, a minute's range, the packets in order. No identity column,
        // as for the depth table: Seq orders the rows, and an id would cost a
        // sequence and eight bytes a row for nothing a read uses.
        builder.HasKey(x => new { x.SecurityId, x.ReceivedUtc, x.Seq });

        builder.Property(x => x.ExchangeSegment).HasMaxLength(16).IsRequired();
        builder.Property(x => x.Symbol).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(10).IsRequired();
        builder.Property(x => x.Note).HasMaxLength(120);
        builder.Property(x => x.Raw).HasColumnType("bytea");
    }
}
