using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="ResearchNotebook"/>.</summary>
public class ResearchNotebookConfiguration : IEntityTypeConfiguration<ResearchNotebook>
{
    public void Configure(EntityTypeBuilder<ResearchNotebook> builder)
    {
        builder.ToTable("research_notebooks");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Title).IsRequired().HasMaxLength(160);

        // text, not jsonb: written and read whole, and never queried inside.
        builder.Property(x => x.CellsJson).IsRequired().HasColumnType("text");
        builder.Property(x => x.OutputsJson).IsRequired().HasColumnType("text");

        // Every update states the version it read, so of two saves started from one version the second fails.
        builder.Property(x => x.Version).IsRequired().IsConcurrencyToken();
        builder.Property(x => x.UpdatedBy).HasMaxLength(100);

        builder.HasOne<AppUser>()
            .WithMany()
            .HasForeignKey(x => x.OwnerUserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.OwnerUserId);
    }
}
