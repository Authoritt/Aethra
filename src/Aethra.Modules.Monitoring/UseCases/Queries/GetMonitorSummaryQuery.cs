using Aethra.Modules.Monitoring.Domain;
using Aethra.Modules.Monitoring.Infrastructure;
using Aethra.Modules.Monitoring.UseCases.Dtos;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Results;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Monitoring.UseCases.Queries;

/// <summary>
/// Conteos agregados de monitores por estado: una sola consulta a BD para el card del dashboard.
/// Un monitor cuya última observación caducó cuenta como <c>Stale</c>, no como su último status.
/// Los monitores deshabilitados se cuentan aparte (no influyen en los conteos de status).
/// </summary>
public sealed record GetMonitorSummaryQuery : IQuery<MonitorOverviewDto>;

internal sealed class GetMonitorSummaryHandler(MonitoringDbContext db, MonitorFreshnessClock freshness)
    : IQueryHandler<GetMonitorSummaryQuery, MonitorOverviewDto>
{
    public async Task<Result<MonitorOverviewDto>> Handle(GetMonitorSummaryQuery request, CancellationToken ct)
    {
        // Se agrega en memoria: la caducidad depende del intervalo de cada monitor y son decenas de filas.
        var rows = await db.Monitors
            .AsNoTracking()
            .Select(m => new { m.IsEnabled, m.LastStatus, m.LastCheckedAt, m.IntervalSec, m.TimeoutMs })
            .ToListAsync(ct).ConfigureAwait(false);
        var counts = rows
            .GroupBy(m => new
            {
                m.IsEnabled,
                m.LastStatus,
                IsStale = m.IsEnabled
                    && freshness.Read(m.LastCheckedAt, m.IntervalSec, m.TimeoutMs).Freshness == MonitorFreshness.Stale,
            })
            .Select(g => new { g.Key.IsEnabled, g.Key.LastStatus, g.Key.IsStale, Count = g.Count() })
            .ToList();

        var total = counts.Sum(c => c.Count);
        var disabled = counts.Where(c => !c.IsEnabled).Sum(c => c.Count);
        var up = counts.Where(c => c.IsEnabled && !c.IsStale && c.LastStatus == MonitorStatus.Up).Sum(c => c.Count);
        var down = counts.Where(c => c.IsEnabled && !c.IsStale && c.LastStatus == MonitorStatus.Down).Sum(c => c.Count);
        var degraded = counts.Where(c => c.IsEnabled && !c.IsStale && c.LastStatus == MonitorStatus.Degraded).Sum(c => c.Count);
        var unknown = counts.Where(c => c.IsEnabled && !c.IsStale && c.LastStatus == MonitorStatus.Unknown).Sum(c => c.Count);
        var stale = counts.Where(c => c.IsStale).Sum(c => c.Count);

        return Result.Success(new MonitorOverviewDto(total, up, down, degraded, unknown, disabled, stale));
    }
}
