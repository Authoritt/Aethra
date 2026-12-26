using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Aethra.Modules.Deployments.Infrastructure.Webhooks;

/// <summary>
/// Una clave (id o cuerpo) de una entrega ya vista. La clave primaria es lo que decide entre réplicas:
/// solo una petición consigue insertarla.
/// </summary>
public sealed class WebhookDelivery
{
    public required string TemplateId { get; init; }

    /// <summary><c>body:&lt;sha256&gt;</c> o <c>delivery:&lt;X-GitHub-Delivery&gt;</c>.</summary>
    public required string Key { get; init; }

    /// <summary>Petición que la reservó; agrupa las dos claves de la misma entrega.</summary>
    public required Guid ClaimId { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

internal sealed class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.ToTable("webhook_deliveries");
        builder.HasKey(d => new { d.TemplateId, d.Key });
        builder.Property(d => d.TemplateId).HasColumnName("template_id").HasMaxLength(64);
        builder.Property(d => d.Key).HasColumnName("key").HasMaxLength(200);
        builder.Property(d => d.ClaimId).HasColumnName("claim_id");
        builder.Property(d => d.ExpiresAt).HasColumnName("expires_at");
        builder.HasIndex(d => d.ClaimId).HasDatabaseName("ix_webhook_deliveries_claim");
        builder.HasIndex(d => d.ExpiresAt).HasDatabaseName("ix_webhook_deliveries_expires");
    }
}
