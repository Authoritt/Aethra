using Aethra.Modules.Services.Domain;
using Aethra.Modules.Services.Infrastructure;
using Aethra.Modules.Services.Infrastructure.Binding;
using Aethra.Modules.Services.Infrastructure.Provisioning;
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
/// Rota la credencial de un binding y hace el primer intento en el acto. Éxito significa que la credencial
/// nueva quedó guardada; está aplicada en todas partes solo si
/// <see cref="ServiceBindingDto.RotationRequestedAt"/> es <c>null</c>.
/// </summary>
public sealed record RotateCredentialsCommand(string BindingId) : ICommand<ServiceBindingDto>;

internal sealed class RotateCredentialsHandler(
    ServicesDbContext db,
    BindingOperationRunner runner,
    IBindingCredentialsCodec codec,
    IClock clock)
    : ICommandHandler<RotateCredentialsCommand, ServiceBindingDto>
{
    public async Task<Result<ServiceBindingDto>> Handle(RotateCredentialsCommand request, CancellationToken cancellationToken)
    {
        // Comparamos por el wrapper tipado (ServiceBindingId) que SI traduce a SQL con el
        // ValueConverter activo. Eso evita materializar toda la tabla en memoria.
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
        if (binding.RevokedAt is not null)
        {
            return Error.Conflict("binding.revoked", "No se pueden rotar credenciales de un binding revocado.");
        }
        if (binding.RevokeRequestedAt is not null)
        {
            return Error.Conflict("binding.revocation_pending",
                "El binding se está revocando: no se pueden rotar sus credenciales.");
        }

        if (!binding.IsAttemptRunning(clock.UtcNow))
        {
            if (binding.RotationRequestedAt is null)
            {
                var current = codec.Decode(binding.CredentialsCipher);
                var next = new BindingCredentials(current.Username, CredentialsGenerator.GeneratePassword(32));
                binding.RequestRotation(codec.Encode(next), clock.UtcNow);
            }
            else
            {
                binding.RequestRotation(binding.PendingCredentialsCipher!, clock.UtcNow);
            }
            if (!await runner.AttemptAsync(binding, cancellationToken) && binding.RevokeRequestedAt is not null)
            {
                return Error.Conflict("binding.revocation_pending",
                    "El binding se empezó a revocar mientras se rotaba: la rotación queda descartada.");
            }
        }
        return ServiceMappers.ToDto(binding, instanceSlug: null);
    }
}
