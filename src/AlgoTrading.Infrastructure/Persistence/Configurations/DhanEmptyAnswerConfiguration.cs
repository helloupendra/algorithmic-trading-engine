using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

public class DhanEmptyAnswerConfiguration : IEntityTypeConfiguration<DhanEmptyAnswer>
{
    public void Configure(EntityTypeBuilder<DhanEmptyAnswer> builder)
    {
        // A plain table, not a hypertable: about 1,800 rows a trading day.
        builder.ToTable("dhan_empty_answers");

        // One row per job, day and request. A job reads a day at a time, so the key
        // leads with both.
        builder.HasKey(x => new { x.Job, x.Day, x.Key });

        builder.Property(x => x.Job).HasMaxLength(32).IsRequired();
        builder.Property(x => x.Key).HasMaxLength(64).IsRequired();
    }
}
