using Aethra.Modules.Cloudflare.Domain;
using Aethra.Modules.Cloudflare.Infrastructure;
using Aethra.Modules.Cloudflare.Infrastructure.Cloudflare;
using Aethra.Modules.Cloudflare.Infrastructure.Sync;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Cloudflare.UseCases.DnsRecords.Commands;

/// <summary>
/// Elimina un DNS record en Cloudflare y la copia local. Si el record nunca se pidió a Cloudflare
/// (sin external_record_id ni operación pendiente) solo se borra el registro local.
/// </summary>
public sealed record DeleteDnsRecordCommand(string RecordId) : ICommand;

internal sealed class DeleteDnsRecordHandler(
    CloudflareDbContext db,
    DnsRecordSynchronizer synchronizer,
    ICloudflareTokenCodec codec,
    IClock clock) : ICommandHandler<DeleteDnsRecordCommand>
{
    public async Task<Result> Handle(DeleteDnsRecordCommand request, CancellationToken cancellationToken)
    {
        var idResult = IdParsing.ParseRecordId(request.RecordId);
        if (idResult.IsFailure)
        {
            return idResult.Error;
        }
        var record = await db.DnsRecords.FirstOrDefaultAsync(r => r.Id == idResult.Value, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return Error.NotFound("cloudflare.record_not_found", $"Record '{request.RecordId}' no existe.");
        }

        if (record.IsSyncInFlight(clock.UtcNow))
        {
            return DnsRecordSynchronizer.InProgress(record);
        }

        if (string.IsNullOrEmpty(record.ExternalRecordId) && record.PendingOperation is null)
        {
            record.MarkRemoved();
            db.DnsRecords.Remove(record);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }

        var zone = await db.Zones.FirstOrDefaultAsync(z => z.Id == record.ZoneId, cancellationToken).ConfigureAwait(false);
        if (zone is null)
        {
            return Error.NotFound("cloudflare.zone_not_found", "Zona padre no existe.");
        }
        string apiToken;
        try
        {
            apiToken = codec.Decode(zone.ApiTokenCipher);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            return Error.Failure("cloudflare.token_decrypt_failed", "No se pudo descifrar el token de la zona.");
        }

        var undo = synchronizer.CaptureUndo(record);
        var reserved = await synchronizer
            .ReserveAsync(record, DnsSyncOperation.Delete, cancellationToken)
            .ConfigureAwait(false);
        if (reserved.IsFailure)
        {
            return reserved.Error;
        }

        var synced = await synchronizer.ApplyAsync(zone, apiToken, record, true, undo).ConfigureAwait(false);
        return synced.IsSuccess ? Result.Success() : synced.Error;
    }
}
