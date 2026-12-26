using Aethra.Modules.Cloudflare.Application.Dtos;
using Aethra.Modules.Cloudflare.Application.Mapping;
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
/// Actualiza campos editables (<c>content</c>, <c>ttl</c>, <c>proxied</c>, <c>comment</c>)
/// de un DNS record. Si todos llegan en null no se hace llamada al API.
/// </summary>
public sealed record UpdateDnsRecordCommand(
    string RecordId,
    string? Content,
    int? Ttl,
    bool? Proxied,
    string? Comment) : ICommand<DnsRecordDto>;

internal sealed class UpdateDnsRecordHandler(
    CloudflareDbContext db,
    DnsRecordSynchronizer synchronizer,
    ICloudflareTokenCodec codec,
    IClock clock) : ICommandHandler<UpdateDnsRecordCommand, DnsRecordDto>
{
    public async Task<Result<DnsRecordDto>> Handle(UpdateDnsRecordCommand request, CancellationToken cancellationToken)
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
        if (string.IsNullOrEmpty(record.ExternalRecordId))
        {
            return Error.Conflict("cloudflare.record_not_synced",
                "El record aun no esta sincronizado con Cloudflare; no se puede actualizar.");
        }

        var now = clock.UtcNow;
        if (record.PendingOperation == DnsSyncOperation.Delete || record.IsSyncInFlight(now))
        {
            return DnsRecordSynchronizer.InProgress(record);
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
        try
        {
            record.UpdateContent(request.Content, request.Ttl, request.Proxied, request.Comment, now);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            return Error.Validation("cloudflare.invalid_record", ex.Message);
        }

        var reserved = await synchronizer
            .ReserveAsync(record, DnsSyncOperation.Update, cancellationToken)
            .ConfigureAwait(false);
        if (reserved.IsFailure)
        {
            return reserved.Error;
        }

        var synced = await synchronizer.ApplyAsync(zone, apiToken, record, false, undo).ConfigureAwait(false);
        return synced.IsSuccess ? CloudflareMappers.ToDto(synced.Value) : synced.Error;
    }
}
