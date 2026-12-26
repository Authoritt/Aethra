using Aethra.Modules.Vms.Domain;
using Aethra.Modules.Vms.Infrastructure;
using Aethra.Modules.Vms.Infrastructure.Provisioning;
using Aethra.Shared.Infrastructure.Cqrs;
using Aethra.Shared.Kernel.Errors;
using Aethra.Shared.Kernel.Ids;
using Aethra.Shared.Kernel.Results;
using Aethra.Shared.Kernel.Time;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Aethra.Modules.Vms.UseCases.Vms.Commands;

/// <summary>
/// Re-instala el satélite usando las credenciales SSH ya cifradas en <c>Vm.SshCredentialsCipher</c>
/// y verificando la clave pública del host contra <c>Vm.SshHostKeyFingerprint</c>.
/// Falla si no hay credenciales guardadas o si no hay huella de host confiable registrada.
/// </summary>
public sealed record ReinstallSatelliteCommand(
    string VmId,
    bool InstallContainerRuntime = false,
    string ContainerRuntime = "docker") : ICommand<AutoInstallSatelliteResult>;

public sealed class ReinstallSatelliteValidator : AbstractValidator<ReinstallSatelliteCommand>
{
    public ReinstallSatelliteValidator()
    {
        RuleFor(c => c.ContainerRuntime)
            .Must(r => r is "docker" or "podman")
            .WithMessage("ContainerRuntime debe ser 'docker' o 'podman'.");
    }
}

internal sealed class ReinstallSatelliteHandler(
    VmsDbContext db,
    IClock clock,
    IConfiguration configuration) : ICommandHandler<ReinstallSatelliteCommand, AutoInstallSatelliteResult>
{
    public async Task<Result<AutoInstallSatelliteResult>> Handle(ReinstallSatelliteCommand request,
        CancellationToken cancellationToken)
    {
        if (!AethraId.TryParse(request.VmId, out var parsed) || parsed.Value.Prefix != "vm")
        {
            return Error.Validation("vm.invalid_id", "ID de VM inválido.");
        }
        var typedId = new VmId(parsed.Value);
        var vm = await db.Vms.FirstOrDefaultAsync(v => v.Id == typedId, cancellationToken);
        if (vm is null)
        {
            return Error.NotFound("vm.not_found", $"No existe la VM '{request.VmId}'.");
        }
        if (vm.SshCredentialsCipher is null)
        {
            return Error.Validation("vm.no_saved_ssh_credentials",
                "No hay credenciales SSH guardadas. Usa el endpoint de auto-install primero.");
        }
        if (vm.SshHostKeyFingerprint is null)
        {
            return Error.Validation("ssh.host_key_required",
                "No hay una huella de host SSH de confianza registrada para esta VM. Ejecute auto-install indicando expectedHostKeyFingerprint para fijarla.");
        }

        var job = InstallationJob.Create(vm.Id, ResolveCentralUrl(configuration), request.ContainerRuntime,
            request.InstallContainerRuntime, vm.SshHostKeyFingerprint, clock.UtcNow);
        var scheduled = await InstallationScheduler.ScheduleAsync(db, vm, job, clock.UtcNow, cancellationToken);
        if (scheduled.IsFailure)
        {
            return scheduled.Error;
        }

        return new AutoInstallSatelliteResult(
            VmId: request.VmId,
            Status: "Installing",
            InstallUrl: $"/api/vms/{request.VmId}/install/status",
            StreamHub: "/hubs/dashboard");
    }

    private static string ResolveCentralUrl(IConfiguration configuration)
    {
        var explicitUrl = configuration["Aethra:CentralPublicUrl"];
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            return explicitUrl.TrimEnd('/');
        }
        return "http://localhost:5000";
    }
}
