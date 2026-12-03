using Nexus.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Nexus.Infrastructure.Data.Configurations;

public class BusinessOrderConfiguration : IEntityTypeConfiguration<BusinessOrder>
{
    public void Configure(EntityTypeBuilder<BusinessOrder> builder)
    {
        builder.HasKey(o => o.Id);

        builder.Property(o => o.Company).HasMaxLength(BusinessOrder.MaxCompanyLength).IsRequired();
        builder.Property(o => o.Document).HasMaxLength(BusinessOrder.MaxDocumentLength).IsRequired();
        builder.Property(o => o.ContactName).HasMaxLength(BusinessOrder.MaxContactNameLength).IsRequired();
        builder.Property(o => o.ContactEmail).HasMaxLength(BusinessOrder.MaxEmailLength).IsRequired();
        builder.Property(o => o.LicenseId).HasMaxLength(BusinessOrder.MaxLicenseIdLength).IsRequired();
        builder.Property(o => o.AmountBrl).HasPrecision(12, 2);
        builder.Property(o => o.AsaasCustomerId).HasMaxLength(100);
        builder.Property(o => o.AsaasSubscriptionId).HasMaxLength(100);
        builder.Property(o => o.PaidPaymentId).HasMaxLength(100);
        builder.Property(o => o.InvoiceUrl).HasMaxLength(500);
        builder.Property(o => o.LicenseKey).HasMaxLength(2000);
        builder.Property(o => o.CreatedByUserId).HasMaxLength(450);

        builder.HasIndex(o => o.LicenseId).IsUnique();

        // The webhook finds the order by the Asaas subscription of the charge.
        builder.HasIndex(o => o.AsaasSubscriptionId)
            .IsUnique()
            .HasFilter("\"AsaasSubscriptionId\" IS NOT NULL");

        builder.HasIndex(o => o.CreatedAtUtc);
    }
}
