using Aethra.Modules.Cloudflare.Domain;
using Aethra.Modules.Cloudflare.Infrastructure.Cloudflare;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Cloudflare.Infrastructure.Sync;

/// <summary>
/// #62 — termina las operaciones DNS interrumpidas entre Cloudflare y la base (caída, reinicio, timeout).
/// Varias réplicas pueden correrlo a la vez: la reserva hace que solo una se quede con cada record.
/// </summary>
internal sealed class DnsReconciliationWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<DnsReconciliationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await ReconcileOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falló la reconciliación de DNS; se reintenta en el próximo ciclo");
            }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        List<DnsRecordId> due;
        using (var scope = scopeFactory.CreateScope())
        {
            var now = scope.ServiceProvider.GetRequiredService<IClock>().UtcNow;
            due = await scope.ServiceProvider.GetRequiredService<CloudflareDbContext>().DnsRecords
                .Where(r => r.PendingOperation != null && r.NextSyncAt <= now)
                .OrderBy(r => r.NextSyncAt)
                .Select(r => r.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var id in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Un scope por record: un guardado fallido no contamina a los demás.
                using var scope = scopeFactory.CreateScope();
                await ReconcileRecordAsync(scope.ServiceProvider, id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falló la reconciliación del DNS record {Id}", id);
            }
        }
    }

    private async Task ReconcileRecordAsync(IServiceProvider services, DnsRecordId id, CancellationToken ct)
    {
        var db = services.GetRequiredService<CloudflareDbContext>();
        var synchronizer = services.GetRequiredService<DnsRecordSynchronizer>();
        var now = services.GetRequiredService<IClock>().UtcNow;

        var record = await db.DnsRecords.FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (record?.PendingOperation is not { } operation || record.NextSyncAt > now)
        {
            return;
        }
        if ((await synchronizer.ReserveAsync(record, operation, ct).ConfigureAwait(false)).IsFailure)
        {
            return; // Otra réplica se quedó con él.
        }

        string apiToken;
        var zone = await db.Zones.FirstOrDefaultAsync(z => z.Id == record.ZoneId, ct).ConfigureAwait(false);
        try
        {
            apiToken = services.GetRequiredService<ICloudflareTokenCodec>()
                .Decode((zone ?? throw new InvalidOperationException("La zona del record ya no existe.")).ApiTokenCipher);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            synchronizer.MarkFailed(record, zone is null ? ex.Message : "No se pudo descifrar el token de la zona.");
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        var name = record.Name;
        var result = await synchronizer.ApplyAsync(zone, apiToken, record, resuming: true, undo: null).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            logger.LogInformation("DNS '{Name}': operación {Operation} interrumpida, terminada", name, operation);
        }
        else
        {
            logger.LogWarning("DNS '{Name}': operación {Operation} sigue pendiente: {Error}",
                name, operation, result.Error.Message);
        }
    }
}
