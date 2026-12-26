using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Aethra.Modules.Deployments.Infrastructure.Jobs;

/// <summary>Mapeo EF Core de <see cref="PipelineJob"/>. Tabla <c>pipeline_jobs</c>.</summary>
internal sealed class PipelineJobConfiguration : IEntityTypeConfiguration<PipelineJob>
{
    public const string OneLeasePerKeyIndex = "ux_pipeline_jobs_leased_key";

    public void Configure(EntityTypeBuilder<PipelineJob> builder)
    {
        builder.ToTable("pipeline_jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Id).HasColumnName("id").UseIdentityAlwaysColumn();
        builder.Property(j => j.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(j => j.TargetId).HasColumnName("target_id").HasMaxLength(64).IsRequired();
        builder.Property(j => j.ConcurrencyKey).HasColumnName("concurrency_key").HasMaxLength(64).IsRequired();
        builder.Property(j => j.Attempts).HasColumnName("attempts").IsRequired();
        builder.Property(j => j.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").IsRequired();
        builder.Property(j => j.AvailableAt).HasColumnName("available_at").HasDefaultValueSql("now()").IsRequired();
        builder.Property(j => j.LeaseToken).HasColumnName("lease_token");
        builder.Property(j => j.LeaseExpiresAt).HasColumnName("lease_expires_at");
        builder.Property(j => j.WaitingSince).HasColumnName("waiting_since");

        // Un build o deployment tiene como mucho un trabajo pendiente.
        builder.HasIndex(j => new { j.Kind, j.TargetId })
            .IsUnique()
            .HasDatabaseName("ux_pipeline_jobs_target");

        // Garantía de la exclusión por clave: aunque dos réplicas elijan a la vez trabajos distintos
        // de la misma Instance, la base solo admite una toma.
        builder.HasIndex(j => new { j.Kind, j.ConcurrencyKey })
            .IsUnique()
            .HasFilter("lease_token IS NOT NULL")
            .HasDatabaseName(OneLeasePerKeyIndex);

        builder.HasIndex(j => new { j.Kind, j.ConcurrencyKey, j.Id })
            .HasDatabaseName("ix_pipeline_jobs_key_order");
    }
}
