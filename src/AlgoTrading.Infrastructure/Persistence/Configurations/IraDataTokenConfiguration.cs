using AlgoTrading.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AlgoTrading.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="IraDataToken"/>.</summary>
public class IraDataTokenConfiguration : IEntityTypeConfiguration<IraDataToken>
{
    public void Configure(EntityTypeBuilder<IraDataToken> builder)
    {
        builder.ToTable("ira_data_tokens");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Label).IsRequired().HasMaxLength(60);
        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Scopes).IsRequired().HasMaxLength(60);
        builder.Property(x => x.CreatedByUserName).IsRequired().HasMaxLength(100);
        builder.Property(x => x.RevokedBy).HasMaxLength(100);

        // Every gateway call looks its token up by hash; two tokens never share one.
        builder.HasIndex(x => x.TokenHash).IsUnique();
        // "Revoke the tokens this admin made", when his sessions are revoked.
        builder.HasIndex(x => x.CreatedByUserId);
    }
}
