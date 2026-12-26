using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure;
using Aethra.Modules.Services.Infrastructure.Reconciliation;
using Aethra.Modules.Services.UseCases.Dtos;
using Aethra.Modules.Services.UseCases.Mapping;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Ids;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using Microsoft.EntityFrameworkCore;

namespace Aethra.Modules.Services.UseCases.Commands;

/// <summary>
/// Pide revocar un binding y hace el primer intento en el acto. Éxito significa que la petición quedó
/// guardada; la credencial está retirada solo si <see cref="ServiceBindingDto.RevokedAt"/> tiene valor.
/// </summary>
public sealed record RevokeBindingCommand(string BindingId) : ICommand<ServiceBindingDto>;

internal sealed class RevokeBindingHandler(ServicesDbContext db, BindingRevoker revoker, IClock clock)
    : ICommandHandler<RevokeBindingCommand, ServiceBindingDto>
{
    public async Task<Result<ServiceBindingDto>> Handle(RevokeBindingCommand request, CancellationToken cancellationToken)
    {
        if (!AethraId.TryParse(request.BindingId, out var parsed) || parsed.Value.Prefix != "bnd")
        {
            return Error.NotFound("binding.not_found", $"Binding '{request.BindingId}' no existe.");
        }
        var typedId = new ServiceBindingId(parsed.Value);

        var binding = await db.ServiceBindings.FirstOrDefaultAsync(b => b.Id == typedId, cancellationToken);
        if (binding is null)
        {
            return Error.NotFound("binding.not_found", $"Binding '{request.BindingId}' no existe.");
        }

        if (binding.RevokedAt is null && !binding.IsAttemptRunning(clock.UtcNow))
        {
            binding.RequestRevoke(clock.UtcNow);
            await revoker.AttemptAsync(binding, cancellationToken);
        }
        return ServiceMappers.ToDto(binding, instanceSlug: null);
    }
}
