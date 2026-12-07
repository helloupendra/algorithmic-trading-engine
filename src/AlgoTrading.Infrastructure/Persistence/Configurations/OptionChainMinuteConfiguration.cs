using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class OptionChainMinuteConfiguration : IEntityTypeConfiguration<OptionChainMinute>
{
    public void Configure(EntityTypeBuilder<OptionChainMinute> builder)
    {
        builder.ToTable("option_chain_minutes");

        // A TimescaleDB hypertable partitioned by MinuteUtc, so the key holds it.
        // The key is also the read every view makes: one underlying, one expiry,
        // a range of minutes. One row per minute, which is what makes a write a
        // plain insert that a retry cannot double.
        builder.HasKey(x => new { x.Underlying, x.ExpiryDate, x.MinuteUtc });

        builder.Property(x => x.Underlying).HasMaxLength(32).IsRequired();
        builder.Property(x => x.Source).HasMaxLength(16).IsRequired();
        builder.Property(x => x.ForwardBasis).HasMaxLength(12).IsRequired();
        builder.Property(x => x.StraddleBasis).HasMaxLength(8);

        foreach (var name in new[]
                 {
                     nameof(OptionChainMinute.SpotPrice), nameof(OptionChainMinute.Forward), nameof(OptionChainMinute.AtmStrike),
                     nameof(OptionChainMinute.StraddlePrice), nameof(OptionChainMinute.SpotAtmStrike), nameof(OptionChainMinute.SpotStraddleLtp),
                     nameof(OptionChainMinute.MaxPain), nameof(OptionChainMinute.CallWall), nameof(OptionChainMinute.PutWall),
                 })
            builder.Property(name).HasPrecision(18, 4);

        builder.Property(x => x.Strikes).HasColumnType("double precision[]").IsRequired();
        foreach (var name in new[]
                 {
                     nameof(OptionChainMinute.CallPrice), nameof(OptionChainMinute.PutPrice),
                     nameof(OptionChainMinute.CallIv), nameof(OptionChainMinute.PutIv), nameof(OptionChainMinute.Iv),
                     nameof(OptionChainMinute.CallDelta), nameof(OptionChainMinute.PutDelta),
                     nameof(OptionChainMinute.Gamma), nameof(OptionChainMinute.Vega), nameof(OptionChainMinute.Theta),
                     nameof(OptionChainMinute.CallVendorIv), nameof(OptionChainMinute.PutVendorIv),
                 })
            builder.Property(name).HasColumnType("real[]").IsRequired();
        foreach (var name in new[]
                 {
                     nameof(OptionChainMinute.CallOi), nameof(OptionChainMinute.PutOi),
                     nameof(OptionChainMinute.CallOiChange), nameof(OptionChainMinute.PutOiChange),
                 })
            builder.Property(name).HasColumnType("bigint[]").IsRequired();
    }
}
