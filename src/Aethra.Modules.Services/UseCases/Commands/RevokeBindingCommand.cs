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

internal sealed class RevokeBindingHandler(ServicesDbContext db, BindingOperationRunner runner, IClock clock)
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

        // Se repite solo si otro proceso (p. ej. una rotación que termina) cambió el binding a la vez: la
        // petición de revocar no se puede perder por eso.
        for (var i = 0; i < 3 && binding.RevokedAt is null; i++)
        {
            var running = binding.IsAttemptRunning(clock.UtcNow);
            if (running && binding.RevokeRequestedAt is not null)
            {
                break;
            }
            binding.RequestRevoke(clock.UtcNow);
            // Con un intento de rotación en marcha basta con guardar la petición: el worker la ejecuta después.
            if (running
                ? await runner.TrySaveAsync(binding, cancellationToken)
                : await runner.AttemptAsync(binding, cancellationToken))
            {
                break;
            }
        }
        if (binding.RevokedAt is null && binding.RevokeRequestedAt is null)
        {
            return Error.Conflict("binding.busy", "El binding está cambiando ahora mismo. Vuelve a intentarlo.");
        }
        return ServiceMappers.ToDto(binding, instanceSlug: null);
    }
}
