using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aethra.Modules.Deployments.Infrastructure.Jobs;

/// <summary>
/// #76 — toma, renovación y cierre de los <see cref="PipelineJob"/>. Cada operación usa su propio
/// <c>DbContext</c> para no mezclarse con el del orquestador. Encolar no pasa por aquí: el trabajo se
/// añade al <c>DbContext</c> que guarda el build o el deployment.
/// </summary>
public sealed class PipelineJobQueue(IServiceScopeFactory scopeFactory, PipelineJobOptions options)
{
    /// <summary>
    /// Toma el trabajo más antiguo disponible, o null si no hay. Dentro de una misma clave solo es
    /// elegible uno: el que ya estaba tomado (si su arrendamiento caducó) o, si no hay, el más antiguo.
    /// </summary>
    public async Task<PipelineJob?> ClaimAsync(PipelineJobKind kind, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeploymentsDbContext>();
        var token = Guid.NewGuid();
        var kindName = kind.ToString();
        try
        {
            var claimed = await db.PipelineJobs.FromSql($"""
                UPDATE deployments.pipeline_jobs AS t
                SET lease_token = {token},
                    lease_expires_at = now() + {options.Lease},
                    attempts = t.attempts + 1
                WHERE t.id = (
                    SELECT j.id FROM deployments.pipeline_jobs AS j
                    WHERE j.kind = {kindName}
                      AND j.available_at <= now()
                      AND (j.lease_token IS NULL OR j.lease_expires_at <= now())
                      AND NOT EXISTS (
                          SELECT 1 FROM deployments.pipeline_jobs AS o
                          WHERE o.kind = j.kind AND o.concurrency_key = j.concurrency_key AND o.id <> j.id
                            AND (o.lease_token IS NOT NULL OR (j.lease_token IS NULL AND o.id < j.id)))
                    ORDER BY j.id
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED)
                RETURNING t.*
                """)
                .AsNoTracking()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return claimed.SingleOrDefault();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Otra réplica tomó a la vez otro trabajo de la misma clave. En la próxima vuelta se ve.
            return null;
        }
    }

    /// <summary>Alarga la toma. False si el trabajo ya no pertenece a esta toma.</summary>
    public Task<bool> RenewAsync(PipelineJob job, CancellationToken ct)
        => ExecuteAsync($"""
            UPDATE deployments.pipeline_jobs
            SET lease_expires_at = now() + {options.Lease}, waiting_since = NULL
            WHERE id = {job.Id} AND lease_token = {job.LeaseToken}
            """, ct);

    /// <summary>Devuelve el trabajo sin gastar el intento: apagado ordenado del proceso.</summary>
    public Task<bool> ReleaseAsync(PipelineJob job, CancellationToken ct)
        => ExecuteAsync($"""
            UPDATE deployments.pipeline_jobs
            SET lease_token = NULL, lease_expires_at = NULL, available_at = now(), attempts = attempts - 1
            WHERE id = {job.Id} AND lease_token = {job.LeaseToken}
            """, ct);

    /// <summary>Devuelve el trabajo sin gastar el intento, a la espera de que se conecte su satélite.</summary>
    public Task<bool> WaitForSatelliteAsync(PipelineJob job, CancellationToken ct)
        => ExecuteAsync($"""
            UPDATE deployments.pipeline_jobs
            SET lease_token = NULL, lease_expires_at = NULL, attempts = attempts - 1,
                available_at = now() + {options.SatellitePollInterval},
                waiting_since = COALESCE(waiting_since, now())
            WHERE id = {job.Id} AND lease_token = {job.LeaseToken}
            """, ct);

    /// <summary>Devuelve el trabajo para reintentarlo más tarde. El intento cuenta.</summary>
    public Task<bool> RetryLaterAsync(PipelineJob job, CancellationToken ct)
        => ExecuteAsync($"""
            UPDATE deployments.pipeline_jobs
            SET lease_token = NULL, lease_expires_at = NULL, available_at = now() + {options.RetryDelay}
            WHERE id = {job.Id} AND lease_token = {job.LeaseToken}
            """, ct);

    /// <summary>Cierra el trabajo: el build o deployment ya está en un estado terminal.</summary>
    public Task<bool> CompleteAsync(PipelineJob job, CancellationToken ct)
        => ExecuteAsync($"""
            DELETE FROM deployments.pipeline_jobs WHERE id = {job.Id} AND lease_token = {job.LeaseToken}
            """, ct);

    /// <summary>True si el trabajo ya agotó la espera por su satélite cuando se tomó.</summary>
    public bool SatelliteWaitExpired(PipelineJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.WaitingSince is { } since
            && job.LeaseExpiresAt is { } expires
            && expires - options.Lease - since >= options.SatelliteWait;
    }

    private async Task<bool> ExecuteAsync(FormattableString sql, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeploymentsDbContext>();
        return await db.Database.ExecuteSqlAsync(sql, ct).ConfigureAwait(false) > 0;
    }
}
