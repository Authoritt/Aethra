using System.Security.Cryptography;
using Aethra.Modules.Deployments.Webhooks;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Deployments.Infrastructure.Webhooks;

/// <summary>
/// <see cref="IWebhookDeliveryLedger"/> sobre PostgreSQL: sobrevive a reinicios y es común a todas las
/// réplicas. Si la base no responde, el webhook falla sin lanzar nada (GitHub lo muestra como fallido).
/// </summary>
internal sealed class EfWebhookDeliveryLedger(DeploymentsDbContext db, IClock clock) : IWebhookDeliveryLedger
{
    /// <summary>Cuánto se recuerda una entrega procesada (GitHub permite «Redeliver» durante 3 días).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(72);

    /// <summary>Tope para lanzar los efectos. El webhook solo encola, y GitHub corta a los 10 s.</summary>
    public static readonly TimeSpan ProcessingLease = TimeSpan.FromMinutes(5);

    private const int MaxPlainDeliveryIdLength = 128;

    public async Task<WebhookDeliveryClaim> ClaimAsync(
        string templateId, string? deliveryId, byte[] body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateId);
        var claimId = Guid.CreateVersion7();
        var now = clock.UtcNow;
        var leaseUntil = now + ProcessingLease;
        // Orden fijo (cuerpo, id): dos peticiones iguales a la vez se esperan, no se bloquean entre sí.
        var keys = KeysFor(deliveryId, body);

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var claimed = 0;
            foreach (var key in keys)
            {
                // claim_id = el propio: si el commit anterior entró pero se perdió la respuesta, el
                // reintento de la estrategia no debe confundirse a sí mismo con una entrega repetida.
                claimed += await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO deployments.webhook_deliveries AS d (template_id, key, claim_id, expires_at)
                    VALUES ({templateId}, {key}, {claimId}, {leaseUntil})
                    ON CONFLICT (template_id, key) DO UPDATE
                        SET claim_id = EXCLUDED.claim_id, expires_at = EXCLUDED.expires_at
                        WHERE d.expires_at <= {now} OR d.claim_id = EXCLUDED.claim_id
                    """, ct).ConfigureAwait(false);
            }

            if (claimed == keys.Count)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new WebhookDeliveryClaim(claimId, WebhookDeliveryStatus.Fresh);
            }

            await tx.RollbackAsync(ct).ConfigureAwait(false);
            var owners = await db.WebhookDeliveries.AsNoTracking()
                .Where(d => d.TemplateId == templateId && keys.Contains(d.Key) && d.ExpiresAt > now)
                .Select(d => d.ClaimId)
                .ToListAsync(ct).ConfigureAwait(false);
            var sameDelivery = keys.Count == 2 && owners.Count == 2 && owners[0] == owners[1];
            return new WebhookDeliveryClaim(
                claimId, sameDelivery ? WebhookDeliveryStatus.AlreadyReceived : WebhookDeliveryStatus.Replay);
        }).ConfigureAwait(false);
    }

    public async Task CompleteAsync(Guid claimId)
    {
        var until = clock.UtcNow + Retention;
        // Sin el token de la petición: los efectos ya salieron aunque GitHub haya colgado.
        await db.WebhookDeliveries.Where(d => d.ClaimId == claimId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ExpiresAt, until), CancellationToken.None)
            .ConfigureAwait(false);
    }

    public async Task ReleaseAsync(Guid claimId)
        => await db.WebhookDeliveries.Where(d => d.ClaimId == claimId)
            .ExecuteDeleteAsync(CancellationToken.None)
            .ConfigureAwait(false);

    private static List<string> KeysFor(string? deliveryId, byte[] body)
    {
        var keys = new List<string>(2) { "body:" + Convert.ToHexString(SHA256.HashData(body)) };
        if (!string.IsNullOrWhiteSpace(deliveryId))
        {
            var id = deliveryId.Trim();
            keys.Add("delivery:" + (id.Length <= MaxPlainDeliveryIdLength
                ? id
                : Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)))));
        }
        return keys;
    }
}
