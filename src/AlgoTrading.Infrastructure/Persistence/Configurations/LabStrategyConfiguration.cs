using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="LabStrategy"/>.</summary>
public class LabStrategyConfiguration : IEntityTypeConfiguration<LabStrategy>
{
    public void Configure(EntityTypeBuilder<LabStrategy> builder)
    {
        builder.ToTable("lab_strategies");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Name).IsRequired().HasMaxLength(120);
        builder.Property(x => x.Text).IsRequired().HasColumnType("text").HasDefaultValue(string.Empty);

        // text, not jsonb: the editor shows the spec back in the order it was written,
        // and jsonb would sort its keys. Nothing on the server reads inside it.
        builder.Property(x => x.SpecJson).HasColumnType("text");

        builder.Property(x => x.CreatedUtc).IsRequired();
        builder.Property(x => x.UpdatedUtc).IsRequired();

        builder.HasIndex(x => x.UserId);
    }
}
