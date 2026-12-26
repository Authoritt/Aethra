using Aethra.Modules.Vms.Domain;
using Aethra.Shared.Contracts.Vms;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Vms.Infrastructure.Lookups;

/// <summary>
/// F12.3 — Implementación EF de <see cref="IPreviewVmPool"/>. Devuelve los VmIds con
/// <c>AcceptsPreviews=true</c>, sin las desconectadas mientras quede alguna que no lo esté. Si lo
/// están todas se devuelven igual: puede recuperarse alguna antes de que el Build termine; si no, el
/// deploy fallará con un error claro y el operador puede ajustar el pool.
/// </summary>
internal sealed class EfPreviewVmPool(VmsDbContext db) : IPreviewVmPool
{
    public async Task<IReadOnlyList<string>> ListAvailableVmIdsAsync(CancellationToken ct)
    {
        var rows = await db.Vms
            .AsNoTracking()
            .Where(v => v.AcceptsPreviews)
            .Select(v => new { v.Id, v.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        // El converter de VmId no se aplica al Select directo; hidratamos a string.
        var reachable = rows.Where(v => v.Status != VmStatus.Disconnected).ToList();
        return (reachable.Count > 0 ? reachable : rows)
            .Select(v => v.Id.ToString())
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
