using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class DhanCasPacketConfiguration : IEntityTypeConfiguration<DhanCasPacket>
{
    public void Configure(EntityTypeBuilder<DhanCasPacket> builder)
    {
        builder.ToTable("dhan_cas_packets");

        // (Id, ReceivedUtc): a TimescaleDB hypertable partitioned by ReceivedUtc,
        // and a hypertable's unique indexes must include the partitioning column.
        builder.HasKey(x => new { x.Id, x.ReceivedUtc });
        builder.Property(x => x.Id).ValueGeneratedOnAdd();

        builder.Property(x => x.Kind).HasMaxLength(16).IsRequired();
        builder.Property(x => x.ExchangeSegment).HasMaxLength(16);
        builder.Property(x => x.Symbol).HasMaxLength(64);
        builder.Property(x => x.IndexName).HasMaxLength(32);

        builder.Property(x => x.Iep).HasPrecision(18, 4);
        builder.Property(x => x.ReferencePrice).HasPrecision(18, 4);
        builder.Property(x => x.IndicativeClose).HasPrecision(18, 4);

        // Read whole and never queried inside; text keeps it byte-for-byte as written.
        builder.Property(x => x.DepthJson).HasColumnType("text");
        builder.Property(x => x.Raw).HasColumnType("bytea").IsRequired();

        // Every read is one day's auction, for one instrument or for all of them.
        builder.HasIndex(x => new { x.SessionDate, x.SecurityId, x.ReceivedUtc })
            .HasDatabaseName("ix_dhan_cas_packets_session_security_time");
    }
}
