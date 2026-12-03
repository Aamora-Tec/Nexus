using Nexus.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Nexus.Infrastructure.Data.Configurations;

public class AsaasWebhookEventConfiguration : IEntityTypeConfiguration<AsaasWebhookEvent>
{
    public void Configure(EntityTypeBuilder<AsaasWebhookEvent> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasMaxLength(100);
        builder.Property(e => e.Type).HasMaxLength(100).IsRequired();

        // The retention sweep deletes by age.
        builder.HasIndex(e => e.ProcessedAtUtc);
    }
}
