using Aethra.Modules.Monitoring.Domain;
using Aethra.Modules.Monitoring.Infrastructure;
using Aethra.Shared.Kernel.Time;
using Microsoft.Extensions.Options;

namespace Aethra.Modules.Monitoring.UseCases;

/// <summary>
/// Evalúa la frescura con el reloj y el MISMO tick efectivo que usa el <c>MonitorWorker</c>: si cada
/// uno leyera el suyo, cambiar <c>Monitoring__TickSeconds</c> volvería "obsoletos" a monitores sanos.
/// </summary>
internal sealed class MonitorFreshnessClock(IClock clock, IOptions<MonitorWorkerOptions> options)
{
    private readonly TimeSpan _tick = TickResuelto.Desde(options.Value.TickSeconds).Efectivo;

    public MonitorFreshnessReading Read(Monitor monitor)
        => Read(monitor.LastCheckedAt, monitor.IntervalSec, monitor.TimeoutMs);

    public MonitorFreshnessReading Read(DateTimeOffset? lastCheckedAt, int intervalSec, int timeoutMs)
    {
        var now = clock.UtcNow;
        var staleAfter = Monitor.StaleAfter(intervalSec, timeoutMs, _tick);
        int? staleInSec = lastCheckedAt is { } checkedAt
            ? (int)Math.Ceiling(Math.Max(0, (checkedAt + staleAfter - now).TotalSeconds))
            : null;
        return new MonitorFreshnessReading(
            Monitor.FreshnessAt(lastCheckedAt, staleAfter, now),
            (int)Math.Ceiling(staleAfter.TotalSeconds),
            staleInSec);
    }
}

internal readonly record struct MonitorFreshnessReading(MonitorFreshness Freshness, int StaleAfterSec, int? StaleInSec);
