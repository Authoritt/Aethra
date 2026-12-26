using Aethra.Modules.Vms.Domain;
using Aethra.Shared.Kernel.Ids;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Aethra.Modules.Vms.Infrastructure.Configurations;

internal sealed class SshHostKeyRotationConfiguration : IEntityTypeConfiguration<SshHostKeyRotation>
{
    public void Configure(EntityTypeBuilder<SshHostKeyRotation> builder)
    {
        builder.ToTable("ssh_host_key_rotations");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(r => r.VmId)
            .HasColumnName("vm_id")
            .HasConversion(id => id.ToString(), s => ParseVmId(s))
            .HasMaxLength(64)
            .IsRequired();
        builder.Property(r => r.PreviousFingerprint).HasColumnName("previous_fingerprint").HasMaxLength(128);
        builder.Property(r => r.NewFingerprint).HasColumnName("new_fingerprint").HasMaxLength(128).IsRequired();
        builder.Property(r => r.ActorType).HasColumnName("actor_type").HasMaxLength(16).IsRequired();
        builder.Property(r => r.ActorId).HasColumnName("actor_id").HasMaxLength(128);
        builder.Property(r => r.Surface).HasColumnName("surface").HasMaxLength(16).IsRequired();
        builder.Property(r => r.RotatedAt).HasColumnName("rotated_at").IsRequired();
        builder.HasIndex(r => new { r.VmId, r.RotatedAt }).HasDatabaseName("ix_ssh_host_key_rotations_vm_rotated_at");
    }

    private static VmId ParseVmId(string s)
        => AethraId.TryParse(s, out var parsed) ? new VmId(parsed.Value) : default;
}
