using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Ids;
using Aethra.Shared.Kernel.Results;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Vms.UseCases.Vms.Queries;

/// <summary>
/// Últimas rotaciones de la huella SSH de una VM, de la más reciente a la más antigua. Responde también
/// para una VM ya borrada: la auditoría la sobrevive.
/// </summary>
public sealed record ListVmHostKeyRotationsQuery(string VmId) : IQuery<IReadOnlyList<HostKeyRotationDto>>;

public sealed record HostKeyRotationDto(
    string? PreviousFingerprint,
    string NewFingerprint,
    string ActorType,
    string? ActorId,
    string Surface,
    DateTimeOffset RotatedAt);

internal sealed class ListVmHostKeyRotationsHandler(VmsDbContext db)
    : IQueryHandler<ListVmHostKeyRotationsQuery, IReadOnlyList<HostKeyRotationDto>>
{
    private const int MaxRows = 100;

    public async Task<Result<IReadOnlyList<HostKeyRotationDto>>> Handle(ListVmHostKeyRotationsQuery request,
        CancellationToken cancellationToken)
    {
        if (!AethraId.TryParse(request.VmId, out var parsed) || parsed.Value.Prefix != "vm")
        {
            return Error.Validation("vm.invalid_id", "ID de VM inválido.");
        }
        var vmId = new VmId(parsed.Value);
        var rows = await db.SshHostKeyRotations.AsNoTracking()
            .Where(r => r.VmId == vmId)
            .OrderByDescending(r => r.RotatedAt)
            .Take(MaxRows)
            .Select(r => new HostKeyRotationDto(r.PreviousFingerprint, r.NewFingerprint, r.ActorType, r.ActorId,
                r.Surface, r.RotatedAt))
            .ToListAsync(cancellationToken);
        return Result.Success<IReadOnlyList<HostKeyRotationDto>>(rows);
    }
}
