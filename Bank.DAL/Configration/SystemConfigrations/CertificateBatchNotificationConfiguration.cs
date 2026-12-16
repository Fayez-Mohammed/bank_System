using Bank.DAL.Models.BaseModels;
using Bank.DAL.Models.SystemModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Bank.DAL.Configration.SystemConfigrations;

public sealed class CertificateBatchNotificationConfiguration : IEntityTypeConfiguration<CertificateBatchNotification>
{
    public void Configure(EntityTypeBuilder<CertificateBatchNotification> builder)
    {
        builder.ToTable("certificate_batch_notifications");
        builder.HasKey(x => x.BatchNo);
        builder.Property(x => x.BatchNo).HasColumnName("batch_no").ValueGeneratedNever();
        builder.Property(x => x.FinalizedAt).HasColumnName("finalized_at");
        builder.HasIndex(x => x.BatchNo, "ix_certificate_batches_waiting").HasFilter("finalized_at IS NULL");
    }
}

public sealed class CertificateBatchDeliveryConfiguration : IEntityTypeConfiguration<CertificateBatchDelivery>
{
    public void Configure(EntityTypeBuilder<CertificateBatchDelivery> builder)
    {
        builder.ToTable("certificate_batch_deliveries");
        builder.HasKey(x => new { x.BatchNo, x.UserId });
        builder.Property(x => x.BatchNo).HasColumnName("batch_no");
        builder.Property(x => x.UserId).HasColumnName("user_id");
        builder.Property(x => x.Extracted).HasColumnName("extracted");
        builder.Property(x => x.Failed).HasColumnName("failed");
        builder.Property(x => x.NeedsReview).HasColumnName("needs_review");
        builder.HasOne<CertificateBatchNotification>().WithMany().HasForeignKey(x => x.BatchNo);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId);
    }
}
