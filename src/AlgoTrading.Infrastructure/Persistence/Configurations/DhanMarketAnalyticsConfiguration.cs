using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="DhanNewsItem"/>.</summary>
public class DhanNewsItemConfiguration : IEntityTypeConfiguration<DhanNewsItem>
{
    public void Configure(EntityTypeBuilder<DhanNewsItem> builder)
    {
        builder.ToTable("dhan_news_items");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.FirstSeenUtc).IsRequired();
        builder.Property(x => x.PublishedText).IsRequired().HasMaxLength(32);
        builder.Property(x => x.Title).IsRequired().HasColumnType("text");
        builder.Property(x => x.Summary).IsRequired().HasColumnType("text");
        builder.Property(x => x.Sentiment).IsRequired().HasMaxLength(16);
        builder.Property(x => x.Category).IsRequired().HasMaxLength(48);
        builder.Property(x => x.SubCategory).IsRequired().HasMaxLength(120);
        builder.Property(x => x.StockName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Isin).IsRequired().HasMaxLength(16);
        builder.Property(x => x.Symbol).IsRequired().HasMaxLength(40);
        builder.Property(x => x.DisplaySymbol).IsRequired().HasMaxLength(64);
        builder.Property(x => x.DedupKey).IsRequired().HasMaxLength(64);

        // The duplicate check: an item is stored once, on its first sighting.
        builder.HasIndex(x => x.DedupKey).IsUnique();

        // "What was known by then", overall and per stock.
        builder.HasIndex(x => x.FirstSeenUtc);
        builder.HasIndex(x => new { x.Symbol, x.FirstSeenUtc });
    }
}

/// <summary>EF configuration for <see cref="DhanMarketMover"/>.</summary>
public class DhanMarketMoverConfiguration : IEntityTypeConfiguration<DhanMarketMover>
{
    public void Configure(EntityTypeBuilder<DhanMarketMover> builder)
    {
        builder.ToTable("dhan_market_movers");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Query).IsRequired().HasMaxLength(40);
        builder.Property(x => x.Category).IsRequired().HasMaxLength(20);
        builder.Property(x => x.SecurityId).IsRequired().HasMaxLength(20);
        builder.Property(x => x.ExchangeSegment).IsRequired().HasMaxLength(16);
        builder.Property(x => x.TradingSymbol).IsRequired().HasMaxLength(64);
        builder.Property(x => x.DisplayName).IsRequired().HasMaxLength(160);
        builder.Property(x => x.Instrument).IsRequired().HasMaxLength(16);
        builder.Property(x => x.UnderlyingSecurityId).IsRequired().HasMaxLength(20);

        builder.Property(x => x.StrikePrice).HasPrecision(18, 2);
        builder.Property(x => x.TickSize).HasPrecision(10, 4);
        builder.Property(x => x.Ltp).HasPrecision(18, 4);
        builder.Property(x => x.Change).HasPrecision(18, 4);
        builder.Property(x => x.ChangePercent).HasPrecision(12, 4);
        builder.Property(x => x.TradedValue).HasPrecision(24, 2);
        builder.Property(x => x.UnderlyingLtp).HasPrecision(18, 4);
        builder.Property(x => x.PremiumDiscount).HasPrecision(18, 4);
        builder.Property(x => x.PremiumDiscountPercent).HasPrecision(12, 4);
        builder.Property(x => x.OpenInterestChangePercent).HasPrecision(14, 4);
        builder.Property(x => x.PutCallRatio).HasPrecision(12, 4);

        // One snapshot answers each query once: a slot taken again after a restart adds nothing.
        builder.HasIndex(x => new { x.SnapshotUtc, x.Query, x.Rank }).IsUnique();
    }
}
