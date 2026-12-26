using Aethra.Modules.Vms.Domain;
using Aethra.Shared.Kernel.Ids;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Aethra.Modules.Vms.Infrastructure.Configurations;

internal sealed class InstallationJobConfiguration : IEntityTypeConfiguration<InstallationJob>
{
    public const string ActivePerVmIndex = "ux_installation_jobs_vm_active";

    public void Configure(EntityTypeBuilder<InstallationJob> builder)
    {
        builder.ToTable("installation_jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(j => j.VmId)
            .HasColumnName("vm_id")
            .HasConversion(new ValueConverter<VmId, string>(id => id.ToString(), s => ParseVmId(s)))
            .HasMaxLength(64)
            .IsRequired();
        builder.Property(j => j.CentralUrl).HasColumnName("central_url").HasMaxLength(2048).IsRequired();
        builder.Property(j => j.ContainerRuntime).HasColumnName("container_runtime").HasMaxLength(32).IsRequired();
        builder.Property(j => j.InstallContainerRuntime).HasColumnName("install_container_runtime").IsRequired();
        builder.Property(j => j.ExpectedHostKeyFingerprint)
            .HasColumnName("expected_host_key_fingerprint").HasMaxLength(128);
        builder.Property(j => j.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(j => j.Attempts).HasColumnName("attempts").IsRequired().IsConcurrencyToken();
        builder.Property(j => j.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(j => j.LeaseExpiresAt).HasColumnName("lease_expires_at");
        builder.Property(j => j.CompletedAt).HasColumnName("completed_at");

        builder.HasOne<Vm>().WithMany().HasForeignKey(j => j.VmId).OnDelete(DeleteBehavior.Cascade);

        // Una sola instalación viva por VM: dos a la vez se pisarían el token y la unit de systemd.
        builder.HasIndex(j => j.VmId)
            .IsUnique()
            .HasFilter("status IN ('Pending', 'Running')")
            .HasDatabaseName(ActivePerVmIndex);
        builder.HasIndex(j => new { j.Status, j.CreatedAt }).HasDatabaseName("ix_installation_jobs_status_created");
    }

    private static VmId ParseVmId(string s)
        => AethraId.TryParse(s, out var parsed) ? new VmId(parsed.Value) : default;
}
