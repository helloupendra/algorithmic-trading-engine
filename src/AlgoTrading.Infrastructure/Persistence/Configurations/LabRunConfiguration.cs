using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="LabRun"/>.</summary>
public class LabRunConfiguration : IEntityTypeConfiguration<LabRun>
{
    public void Configure(EntityTypeBuilder<LabRun> builder)
    {
        builder.ToTable("lab_runs", table =>
            table.HasCheckConstraint("CK_lab_runs_Status", IncidentConfiguration.SqlIn("Status", LabRunStatus.All)));

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Name).IsRequired().HasMaxLength(120);
        builder.Property(x => x.SpecJson).IsRequired().HasColumnType("text");
        builder.Property(x => x.FromDate).IsRequired().HasColumnType("date");
        builder.Property(x => x.ToDate).IsRequired().HasColumnType("date");
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16);
        builder.Property(x => x.Progress).IsRequired();
        builder.Property(x => x.Message).HasColumnType("text");

        // jsonb: the runs list reads summary.net and summary.trades inside it, so a
        // list of runs never carries a whole report (every trade) per row.
        builder.Property(x => x.ResultJson).HasColumnType("jsonb");

        builder.Property(x => x.Error).HasColumnType("text");
        builder.Property(x => x.CreatedUtc).IsRequired();

        // A run outlives the saved strategy it came from: it carries its own spec.
        builder.HasOne<LabStrategy>()
            .WithMany()
            .HasForeignKey(x => x.StrategyId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(x => x.StrategyId);
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.UserId);
    }
}
