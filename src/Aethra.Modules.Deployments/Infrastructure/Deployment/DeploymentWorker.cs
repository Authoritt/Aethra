using Aethra.Modules.Deployments.Domain.Deployment;
using Aethra.Modules.Deployments.Infrastructure.Jobs;
using Aethra.Shared.Contracts.Containers;
using Aethra.Shared.Contracts.Projects;
using Aethra.Shared.Kernel.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aethra.Modules.Deployments.Infrastructure.Deployment;

/// <summary>
/// Ejecuta los deployments encolados en <c>pipeline_jobs</c>, de uno en uno por proceso. Dos deployments
/// de la misma Instance nunca corren a la vez, ni siquiera en réplicas distintas. Ver
/// <see cref="PipelineWorker"/>.
/// </summary>
public sealed class DeploymentWorker(
    PipelineJobQueue queue,
    PipelineJobOptions options,
    IServiceScopeFactory scopeFactory,
    ILogger<DeploymentWorker> logger)
    : PipelineWorker(PipelineJobKind.Deployment, queue, options, scopeFactory, logger)
{
    protected override async Task<bool> IsSatelliteReadyAsync(IServiceProvider services, PipelineJob job,
        CancellationToken ct)
    {
        var instance = await services.GetRequiredService<IInstanceLookup>()
            .GetByIdAsync(job.ConcurrencyKey, ct).ConfigureAwait(false);
        // Sin Instance no hay a quién esperar: el orquestador lo cierra con instance_not_found.
        return instance is null
            || services.GetRequiredService<ISatelliteConnectionRegistry>().IsConnected(instance.TargetVmId);
    }

    protected override Task RunAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        => services.GetRequiredService<IDeploymentOrchestrator>().RunAsync(TargetOf(job), ct);

    protected override Task AbandonAsync(IServiceProvider services, PipelineJob job, CancellationToken ct)
        => services.GetRequiredService<IDeploymentOrchestrator>().AbandonAsync(TargetOf(job), ct);

    private static DeploymentId TargetOf(PipelineJob job)
        => AethraId.TryParse(job.TargetId, out var id) ? new DeploymentId(id.Value) : default;
}
