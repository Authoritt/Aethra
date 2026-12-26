using System.Globalization;
using System.Net;
using Aethra.Modules.Cloudflare.Domain;
using Aethra.Modules.Cloudflare.Infrastructure.Cloudflare;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Cloudflare.Infrastructure.Sync;

/// <summary>
/// #62 — única vía para cambiar un DNS record en Cloudflare: guardar la intención
/// (<see cref="ReserveAsync"/>), llamar al API y guardar el resultado (<see cref="ApplyAsync"/>). Si algo se
/// interrumpe en medio, la fila queda pendiente y <see cref="DnsReconciliationWorker"/> termina el trabajo.
/// </summary>
internal sealed class DnsRecordSynchronizer(
    CloudflareDbContext db,
    ICloudflareApiClient api,
    IClock clock,
    ILogger<DnsRecordSynchronizer> logger)
{
    /// <summary>Plazo de la reserva. Debe superar a <see cref="RemoteTimeout"/> más el guardado del resultado.</summary>
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan RemoteTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

    public static Error InProgress(DnsRecord record) => Error.Conflict(
        "cloudflare.record_sync_pending",
        $"El record '{record.Name}' tiene una operación pendiente con Cloudflare; Aethra la termina sola en unos minutos.");

    /// <summary>
    /// Guarda la intención antes de tocar Cloudflare. Falla si otro proceso se quedó antes con el record, y
    /// entonces no se debe llamar al API.
    /// </summary>
    public async Task<Result> ReserveAsync(DnsRecord record, DnsSyncOperation operation, CancellationToken cancellationToken)
    {
        record.BeginSync(operation, clock.UtcNow + Lease);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (DbUpdateConcurrencyException)
        {
            return InProgress(record);
        }
    }

    /// <summary>Devuelve el record a su estado actual si Cloudflare rechaza lo que se le va a pedir.</summary>
    public Action CaptureUndo(DnsRecord record)
    {
        var entry = db.Entry(record);
        var previous = entry.CurrentValues.Clone();
        return () =>
        {
            // La versión no se restaura: volver a un valor ya usado anularía el control de concurrencia.
            previous[nameof(DnsRecord.SyncVersion)] = record.SyncVersion + 1;
            entry.CurrentValues.SetValues(previous);
        };
    }

    /// <summary>
    /// Ejecuta la operación reservada. No recibe el token de la petición a propósito: cancelar a medias dejaría
    /// sin saber si Cloudflare la aplicó.
    /// </summary>
    /// <param name="zone">Zona del record.</param>
    /// <param name="apiToken">Token API en plano.</param>
    /// <param name="record">Record ya reservado.</param>
    /// <param name="resuming">Un intento anterior pudo aplicarse: se mira Cloudflare antes de repetirlo.</param>
    /// <param name="undo">Qué hacer si Cloudflare la rechaza; nulo = sigue pendiente y se reintenta.</param>
    public async Task<Result<DnsRecord>> ApplyAsync(
        CloudflareZone zone, string apiToken, DnsRecord record, bool resuming, Action? undo)
    {
        DnsRecord applied;
        try
        {
            using var timeout = new CancellationTokenSource(RemoteTimeout);
            applied = await CallRemoteAsync(zone, apiToken, record, resuming, timeout.Token).ConfigureAwait(false);
        }
        catch (CloudflareApiException ex) when (IsRejection(ex))
        {
            if (undo is null)
            {
                MarkFailed(record, ex.Message);
            }
            else
            {
                undo();
            }
            await TrySaveAsync(record).ConfigureAwait(false);
            return Error.Failure(
                "cloudflare.api_error",
                string.Create(CultureInfo.InvariantCulture, $"Cloudflare rechazo la operacion (code {ex.Code}): {ex.Message}"));
        }
        catch (Exception ex)
        {
            // Timeout, corte de red o 5xx: puede haberse aplicado o no.
            logger.LogWarning(ex, "DNS '{Name}': Cloudflare no confirmó la operación {Operation}; queda pendiente",
                record.Name, record.PendingOperation);
            MarkFailed(record, ex is OperationCanceledException ? "Cloudflare no respondió a tiempo." : ex.Message);
            await TrySaveAsync(record).ConfigureAwait(false);
            return Error.Failure(
                "cloudflare.sync_pending",
                $"Cloudflare no confirmó el cambio de '{record.Name}'. Aethra lo reintenta solo; el record figura pendiente.");
        }

        return await TrySaveAsync(record).ConfigureAwait(false)
            ? applied
            : Error.Failure(
                "cloudflare.sync_pending",
                $"Cloudflare aplicó el cambio de '{record.Name}' pero Aethra no pudo guardarlo. Se reconcilia solo; el record figura pendiente.");
    }

    /// <summary>
    /// Cloudflare no admite dos records con el mismo tipo, nombre y contenido, así que esa terna identifica
    /// al que creó un intento anterior cuyo id se perdió.
    /// </summary>
    public static bool IsSameRecord(DnsRecord local, CloudflareDnsRecordInfo remote)
        => string.Equals(local.Type.ToString(), remote.Type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(local.Name, remote.Name, StringComparison.OrdinalIgnoreCase)
            && local.Type switch
            {
                DnsRecordType.TXT => string.Equals(
                    local.Content.Trim('"'), remote.Content.Trim('"'), StringComparison.Ordinal),
                DnsRecordType.A or DnsRecordType.AAAA when IPAddress.TryParse(local.Content, out var a)
                    && IPAddress.TryParse(remote.Content, out var b) => a.Equals(b),
                _ => string.Equals(
                    local.Content.TrimEnd('.'), remote.Content.TrimEnd('.'), StringComparison.OrdinalIgnoreCase),
            };

    private async Task<DnsRecord> CallRemoteAsync(
        CloudflareZone zone, string apiToken, DnsRecord record, bool resuming, CancellationToken ct)
    {
        switch (record.PendingOperation)
        {
            case DnsSyncOperation.Create:
                return await CreateAsync(zone, apiToken, record, resuming, ct).ConfigureAwait(false);

            case DnsSyncOperation.Update:
                try
                {
                    await api.UpdateDnsRecordAsync(
                        zone.ZoneId,
                        record.ExternalRecordId!,
                        apiToken,
                        new UpdateDnsRecordRequest(
                            record.Type.ToString(), record.Name, record.Content, record.Ttl, record.Proxied, record.Comment),
                        ct).ConfigureAwait(false);
                }
                catch (CloudflareApiException ex) when (resuming && ex.StatusCode == 404)
                {
                    logger.LogWarning("DNS '{Name}': el record ya no existe en Cloudflare; se quita la copia local", record.Name);
                    record.MarkRemoved();
                    db.DnsRecords.Remove(record);
                    return record;
                }
                record.CompleteUpdate(clock.UtcNow);
                return record;

            case DnsSyncOperation.Delete:
                var externalId = string.IsNullOrEmpty(record.ExternalRecordId)
                    ? (await FindRemoteAsync(zone, apiToken, record, ct).ConfigureAwait(false))?.Id
                    : record.ExternalRecordId;
                if (externalId is not null)
                {
                    try
                    {
                        await api.DeleteDnsRecordAsync(zone.ZoneId, externalId, apiToken, ct).ConfigureAwait(false);
                    }
                    catch (CloudflareApiException ex) when (ex.StatusCode == 404)
                    {
                        // Ya estaba borrado en Cloudflare — purgar localmente es consistente.
                    }
                }
                record.MarkRemoved();
                db.DnsRecords.Remove(record);
                return record;

            default:
                throw new InvalidOperationException($"El record '{record.Id}' no tiene una operación pendiente.");
        }
    }

    private async Task<DnsRecord> CreateAsync(
        CloudflareZone zone, string apiToken, DnsRecord record, bool resuming, CancellationToken ct)
    {
        var remote = resuming ? await FindRemoteAsync(zone, apiToken, record, ct).ConfigureAwait(false) : null;
        if (remote is null)
        {
            var createdId = await api.CreateDnsRecordAsync(
                zone.ZoneId,
                apiToken,
                new CreateDnsRecordRequest(
                    record.Type.ToString(), record.Name, record.Content, record.Ttl, record.Proxied, record.Comment),
                ct).ConfigureAwait(false);
            record.MarkSynced(createdId, clock.UtcNow);
            return record;
        }

        var tracked = await db.DnsRecords
            .FirstOrDefaultAsync(r => r.ExternalRecordId == remote.Id, ct)
            .ConfigureAwait(false);
        if (tracked is not null)
        {
            // Ya había otra fila para ese record: la pendiente sobra.
            db.DnsRecords.Remove(record);
            return tracked;
        }

        // Manda lo que hay en Cloudflare: si alguien lo ajustó entretanto, no se le pisa.
        var now = clock.UtcNow;
        record.UpdateContent(null, remote.Ttl, remote.Proxied, remote.Comment, now);
        record.MarkSynced(remote.Id, now);
        return record;
    }

    private async Task<CloudflareDnsRecordInfo?> FindRemoteAsync(
        CloudflareZone zone, string apiToken, DnsRecord record, CancellationToken ct)
    {
        var remote = await api.ListDnsRecordsAsync(zone.ZoneId, apiToken, ct).ConfigureAwait(false);
        return remote.FirstOrDefault(r => IsSameRecord(record, r));
    }

    /// <summary>Respuesta que garantiza que Cloudflare NO aplicó el cambio.</summary>
    private static bool IsRejection(CloudflareApiException ex)
        => ex.StatusCode is >= 400 and < 500 and not 408 and not 429
            || (ex.StatusCode is >= 200 and < 300 && ex.Code != 0);

    public void MarkFailed(DnsRecord record, string error)
    {
        var seconds = Math.Min(30 * Math.Pow(2, Math.Clamp(record.SyncAttempts - 1, 0, 10)), MaxBackoff.TotalSeconds);
        record.MarkSyncFailed(error, clock.UtcNow.AddSeconds(seconds));
    }

    private async Task<bool> TrySaveAsync(DnsRecord record)
    {
        try
        {
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            // La intención guardada antes de llamar a Cloudflare sigue en la base: el worker la retoma al vencer.
            logger.LogError(ex, "DNS '{Name}': no se pudo guardar el resultado; se reconciliará solo", record.Name);
            return false;
        }
    }
}
