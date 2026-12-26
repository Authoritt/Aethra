using Aethra.Shared.Infrastructure.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Projects.Infrastructure;

/// <summary>
/// Borrado en cascada de aggregates del módulo junto con sus env vars y secretos. Estos son
/// polimórficos por <c>scope_id</c>, SIN FK: la base no los arrastra, así que cualquier borrado que no
/// pase por aquí deja secretos huérfanos de un recurso que ya no existe.
/// </summary>
internal static class ScopedCascadeDelete
{
    /// <param name="scopeIds">Ids de todos los aggregates que se borran.</param>
    /// <param name="stageRemovalAsync">
    /// Encola los eventos de limpieza y marca los aggregates para borrar. NO guarda. Va dentro de la
    /// unidad reintentable a propósito: si los eventos se encolaran antes, un fallo transitorio entre
    /// el guardado y el commit los dejaría como ya insertados en el ChangeTracker, el rollback los
    /// quitaría de la base y el reintento borraría el recurso sin avisar a Proxy, Cloudflare,
    /// Monitoring ni Deployments.
    /// </param>
    public static Task DeleteWithScopedConfigurationAsync(
        this ProjectsDbContext db,
        IReadOnlyCollection<string> scopeIds,
        Func<Task> stageRemovalAsync,
        CancellationToken ct)
    {
        // NpgsqlRetryingExecutionStrategy exige que las transacciones manuales vayan dentro de ella.
        var strategy = db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(async () =>
        {
            // Si el intento anterior falló en el propio guardado, sus eventos siguen pendientes y
            // saldrían duplicados junto con los de este intento.
            foreach (var pending in db.ChangeTracker.Entries<OutboxMessage>()
                .Where(e => e.State == EntityState.Added)
                .ToList())
            {
                pending.State = EntityState.Detached;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.EnvironmentVariables.Where(e => scopeIds.Contains(e.ScopeId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.Secrets.Where(s => scopeIds.Contains(s.ScopeId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await stageRemovalAsync().ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        });
    }
}
