using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class DhanGlobalBarConfiguration : IEntityTypeConfiguration<DhanGlobalBar>
{
    public void Configure(EntityTypeBuilder<DhanGlobalBar> builder)
    {
        builder.ToTable("dhan_global_bars");

        // A TimescaleDB hypertable partitioned by BarStartUtc, so the key holds it.
        // The key is the only index, in the order every read asks: one listing, a
        // time range. No identity column: a listing has one bar a minute.
        builder.HasKey(x => new { x.SecurityId, x.BarStartUtc });

        builder.Property(x => x.Ticker).HasMaxLength(16).IsRequired();
        builder.Property(x => x.Open).HasPrecision(12, 4);
        builder.Property(x => x.High).HasPrecision(12, 4);
        builder.Property(x => x.Low).HasPrecision(12, 4);
        builder.Property(x => x.Close).HasPrecision(12, 4);
    }
}

public class DhanGlobalSessionConfiguration : IEntityTypeConfiguration<DhanGlobalSession>
{
    public void Configure(EntityTypeBuilder<DhanGlobalSession> builder)
    {
        builder.ToTable("dhan_global_sessions");

        // About twenty rows a night: a plain table, kept whole in the daily dump.
        builder.HasKey(x => new { x.SessionDate, x.SecurityId });
        builder.HasIndex(x => new { x.Ticker, x.SessionDate });

        builder.Property(x => x.Ticker).HasMaxLength(16).IsRequired();
        builder.Property(x => x.Role).HasMaxLength(16).IsRequired();
        builder.Property(x => x.NseSymbol).HasMaxLength(64);
        builder.Property(x => x.TradeTimeReading).HasMaxLength(16);
        builder.Property(x => x.NseSharesPerUnit).HasPrecision(10, 4);
        foreach (var price in new[]
                 {
                     nameof(DhanGlobalSession.PrevClose), nameof(DhanGlobalSession.Open), nameof(DhanGlobalSession.High),
                     nameof(DhanGlobalSession.Low), nameof(DhanGlobalSession.Close), nameof(DhanGlobalSession.DhanOpen),
                     nameof(DhanGlobalSession.DhanHigh), nameof(DhanGlobalSession.DhanLow), nameof(DhanGlobalSession.DhanClose),
                     nameof(DhanGlobalSession.UpperCircuit), nameof(DhanGlobalSession.LowerCircuit),
                     nameof(DhanGlobalSession.High52Week), nameof(DhanGlobalSession.Low52Week),
                 })
        {
            builder.Property(price).HasPrecision(12, 4);
        }
    }
}
