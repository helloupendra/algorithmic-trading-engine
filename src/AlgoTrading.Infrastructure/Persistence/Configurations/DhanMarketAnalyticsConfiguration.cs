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

        // Full-text search over the headline and its summary, for the data gateway's news search (api/data/news?q=).
        // An expression index, to_tsvector('english', "Title" || ' ' || "Summary"): a query uses it only when it
        // writes the same expression (GatewayNews.Matching). About 300 bytes of tsvector a row; 50,000 rows a year.
        builder.HasIndex(x => new { x.Title, x.Summary }, "IX_dhan_news_items_search")
            .HasMethod("GIN")
            .IsTsVectorExpressionIndex(SearchConfiguration);
    }

    /// <summary>The text-search configuration of the news search: English stemming ("orders" finds "order").</summary>
    public const string SearchConfiguration = "english";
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

/// <summary>EF configuration for <see cref="DhanTechnicalCheck"/>.</summary>
public class DhanTechnicalCheckConfiguration : IEntityTypeConfiguration<DhanTechnicalCheck>
{
    public void Configure(EntityTypeBuilder<DhanTechnicalCheck> builder)
    {
        builder.ToTable("dhan_technical_checks");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Symbol).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Timeframe).IsRequired().HasMaxLength(4);
        builder.Property(x => x.Indicator).IsRequired().HasMaxLength(24);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16);
        builder.Property(x => x.CandleSource).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Note).IsRequired().HasMaxLength(400);

        // One comparison per day, symbol, candle length and indicator.
        builder.HasIndex(x => new { x.CheckDay, x.Symbol, x.Timeframe, x.Indicator }).IsUnique();
    }
}

/// <summary>EF configuration for <see cref="DhanCompanyInfoSnapshot"/>.</summary>
public class DhanCompanyInfoSnapshotConfiguration : IEntityTypeConfiguration<DhanCompanyInfoSnapshot>
{
    public void Configure(EntityTypeBuilder<DhanCompanyInfoSnapshot> builder)
    {
        builder.ToTable("dhan_company_info");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Symbol).IsRequired().HasMaxLength(40);
        builder.Property(x => x.Sector).IsRequired().HasMaxLength(120);
        builder.Property(x => x.Industry).IsRequired().HasMaxLength(160);
        builder.Property(x => x.ReportingPeriod).IsRequired().HasMaxLength(16);
        // jsonb: research reads inside it (the industry averages are only there).
        builder.Property(x => x.RawJson).IsRequired().HasColumnType("jsonb");

        builder.Property(x => x.MarketCapCr).HasPrecision(20, 2);
        builder.Property(x => x.EbitdaCr).HasPrecision(20, 2);
        builder.Property(x => x.DividendYield).HasPrecision(18, 4);
        builder.Property(x => x.Eps).HasPrecision(18, 4);
        builder.Property(x => x.BookValue).HasPrecision(18, 4);
        builder.Property(x => x.High52Week).HasPrecision(18, 4);
        builder.Property(x => x.Low52Week).HasPrecision(18, 4);
        builder.Property(x => x.PeRatio).HasPrecision(18, 4);
        builder.Property(x => x.PbRatio).HasPrecision(18, 4);
        builder.Property(x => x.DebtToEquity).HasPrecision(18, 4);
        builder.Property(x => x.PeToSectorPe).HasPrecision(18, 4);
        builder.Property(x => x.Roe).HasPrecision(18, 4);
        builder.Property(x => x.Roce).HasPrecision(18, 4);
        builder.Property(x => x.PromoterHolding).HasPrecision(9, 4);
        builder.Property(x => x.FiiHolding).HasPrecision(9, 4);
        builder.Property(x => x.FiiHoldingChange).HasPrecision(9, 4);
        builder.Property(x => x.DiiHolding).HasPrecision(9, 4);
        builder.Property(x => x.DiiHoldingChange).HasPrecision(9, 4);
        builder.Property(x => x.PublicHolding).HasPrecision(9, 4);

        // One row per stock per week: each week's snapshot is kept beside the last.
        builder.HasIndex(x => new { x.WeekOf, x.Symbol }).IsUnique();
        // A stock's history, newest first.
        builder.HasIndex(x => new { x.Symbol, x.WeekOf });
    }
}
